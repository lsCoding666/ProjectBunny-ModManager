using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using SharpCompress.Archives;
using SharpCompress.Readers;

namespace ProjectBunny.Core.Services;

public sealed class Dx12ModService
{
    public const string StoreFolder = "DX12ModManager";
    public const string CoreFolderName = "core";
    public const string CoreIniRelativePath = @"DX12ModManager\core\pb_core.ini";
    public const string SharedFlatNormalResourceName = @"Resource\PB\FlatNormalMap";
    public const string SharedEmptyGlowResourceName = @"Resource\PB\EmptyGlowMap";
    public const string SharedDiffuseResourceName = @"Resource\PB\Diffuse";
    public const string SharedNormalMapResourceName = @"Resource\PB\NormalMap";
    public const string SharedLightMapResourceName = @"Resource\PB\LightMap";
    public const string SharedMaterialMapResourceName = @"Resource\PB\MaterialMap";
    public const string SharedGlowMapResourceName = @"Resource\PB\GlowMap";
    public const string SharedSetTexturesCommandListName = @"CommandList\PB\SetTextures";
    public const string SharedCensorHintVarName = @"$\PB\censor_hint";
    public const string SharedSkipLightMapVarName = @"$\PB\skip_lightmap";
    public const string SharedTtlDrawCommandListName = @"CommandList\PB\TTLDraw";
    public const string SharedTtlBlendCustomShaderName = @"CustomShader\PB\TTLBlend";
    public const string SharedTtlMaskTexResourceName = @"Resource\PB\TTLMaskTex";
    public const string SharedTtlCutoutTexResourceName = @"Resource\PB\TTLCutoutTex";
    public const string SharedTtlEnabledVarName = @"$\PB\ttl_enabled";
    public const string SharedTtlAlphaVarName = @"$\PB\ttl_alpha";
    public const string SharedTtlCountVarName = @"$\PB\ttl_count";
    public const string SharedTtlStartVarName = @"$\PB\ttl_start";
    public const string SharedTtlBaseVarName = @"$\PB\ttl_base";
    public const string SharedTtlAutoVarName = @"$\PB\ttl_auto";
    public const string SharedTtlHasMaskVarName = @"$\PB\ttl_has_mask";
    public const string SharedTtlHasCutoutVarName = @"$\PB\ttl_has_cutout";
    public const string SharedTtlSplitSheerVarName = @"$\PB\ttl_split_sheer";
    public const string SharedTtlMaskChannelVarName = @"$\PB\ttl_mask_channel";
    public const string SharedTtlMaskInvertVarName = @"$\PB\ttl_mask_invert";
    public const string SharedTtlVVarName = @"$\PB\ttl_v";
    public const string SharedTtlThresholdVarName = @"$\PB\ttl_threshold";
    public const string SharedRfxRunCommandListName = @"CommandList\PB\RFXRun";
    public const string SharedRfxDrawCommandListName = @"CommandList\PB\RFXDraw";
    public const string SharedRfxResetCommandListName = @"CommandList\PB\RFXReset";
    public const string SharedRfxCutoutPrepassCommandListName = @"CommandList\PB\RFXCutoutPrepass";
    public const string SharedRfxGlowPostpassCommandListName = @"CommandList\PB\RFXGlowPostpass";
    public const string SharedRfxPendingMaskResourceName = @"Resource\PB\RFXPendingMask";
    public const string SharedRfxPendingGlowResourceName = @"Resource\PB\RFXPendingGlow";
    public const string SharedRfxPendingHasFxVarName = @"$\PB\rfx_pending_has_fx";
    public const string SharedRfxPendingHasGlowVarName = @"$\PB\rfx_pending_has_glow";
    public const string SharedRfxPendingBrightnessVarName = @"$\PB\rfx_pending_brightness";
    public const string SharedRfxPendingInterpolateVarName = @"$\PB\rfx_pending_interpolate";
    public const string SharedRfxPendingHVarName = @"$\PB\rfx_pending_h";
    public const string SharedRfxPendingSVarName = @"$\PB\rfx_pending_s";
    public const string SharedRfxPendingVVarName = @"$\PB\rfx_pending_v";
    public const string SharedRfxCountVarName = @"$\PB\rfx_count";
    public const string SharedRfxStartVarName = @"$\PB\rfx_start";
    public const string SharedRfxBaseVarName = @"$\PB\rfx_base";
    public const string SharedRfxAutoVarName = @"$\PB\rfx_auto";
    public const string SharedRfxCutoutReadyVarName = @"$\PB\rfx_cutout_ready";
    public const string SharedIsColorPassVarName = @"$\PB\pb_is_color_pass";
    public const string SharedIsOutlinePassVarName = @"$\PB\pb_is_outline_pass";
    public const string SharedKmcClearCommandListName = @"CommandList\PB\KMCClear";
    public const string SharedKmcSetParamsCommandListName = @"CommandList\PB\KMCSetParams";
    public const string SharedKmcApplyCommandListName = @"CommandList\PB\KMCApply";
    public const string SharedKmcDrawCommandListName = @"CommandList\PB\KMCDraw";
    public const string SharedKmcResetCommandListName = @"CommandList\PB\KMCReset";
    public const string SharedKmcMc1ResourceName = @"Resource\PB\KMCMc1";
    public const string SharedKmcMask1ResourceName = @"Resource\PB\KMCMask1";
    public const string SharedKmcMc2ResourceName = @"Resource\PB\KMCMc2";
    public const string SharedKmcMask2ResourceName = @"Resource\PB\KMCMask2";
    public const string SharedKmcMc3ResourceName = @"Resource\PB\KMCMc3";
    public const string SharedKmcMask3ResourceName = @"Resource\PB\KMCMask3";
    public const string SharedKmcBlend1VarName = @"$\PB\kmc_blend1";
    public const string SharedKmcOp1VarName = @"$\PB\kmc_op1";
    public const string SharedKmcStr1VarName = @"$\PB\kmc_str1";
    public const string SharedKmcMaskOp1VarName = @"$\PB\kmc_mask_op1";
    public const string SharedKmcBlend2VarName = @"$\PB\kmc_blend2";
    public const string SharedKmcOp2VarName = @"$\PB\kmc_op2";
    public const string SharedKmcStr2VarName = @"$\PB\kmc_str2";
    public const string SharedKmcMaskOp2VarName = @"$\PB\kmc_mask_op2";
    public const string SharedKmcBlend3VarName = @"$\PB\kmc_blend3";
    public const string SharedKmcOp3VarName = @"$\PB\kmc_op3";
    public const string SharedKmcStr3VarName = @"$\PB\kmc_str3";
    public const string SharedKmcMaskOp3VarName = @"$\PB\kmc_mask_op3";
    public const string SharedKmcCountVarName = @"$\PB\kmc_count";
    public const string SharedKmcStartVarName = @"$\PB\kmc_start";
    public const string SharedKmcBaseVarName = @"$\PB\kmc_base";
    public const string SharedKmcAutoVarName = @"$\PB\kmc_auto";
    public const string CaptureSuspendedFileName = "capture-suspended-includes.json";
    public const string ProbeSkipRelativePath = @"DX12ModManager\probe-skip.ini";
    public const string LegacyIni = "port.ini";
    public const string ManualPrefix = "manual:";
    public const string FormatId = "project-bunny-dx12";
    public const string PackageManifestName = "dx12-mod.json";
    public const string InstallRecordName = ".package.json";
    public const string Uncategorized = "未分类";

    private static readonly Regex ModIdRegex = new(@"^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.Compiled);
    private static readonly Regex F9DumpBinRegex = new(@"^([0-9a-fA-F]{16}-(?:vs|hs|ds|gs|ps|cs))\.bin$", RegexOptions.Compiled);
    private static readonly Regex PreSkinCsHashLineRegex = new(
        @"^(?<prefix>[ \t]*cs_hash[ \t]*=[ \t]*)(?<hash>[0-9a-fA-F]{8,16})(?<suffix>[ \t]*(?:;.*)?)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly string[] F9DumpSummaryFiles =
    [
        "PsoResourceSummaryDX12.txt",
        "ShaderAnalysis.txt",
        "ShaderUsage.txt",
        "pso_log.txt"
    ];

    private static readonly HashSet<string> AllowedAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ini", ".buf", ".bin", ".ib", ".vb", ".vb0", ".vb1", ".vb2", ".vb3", ".fmt", ".raw", ".dat",
        ".assets", ".asset", ".bytes", ".res",
        ".dds", ".hlsl", ".hlsli", ".cso", ".dxil", ".dxilp", ".dxbc", ".png", ".jpg", ".jpeg", ".tga", ".bmp", ".webp",
        ".md", ".txt", ".json", ".tsv", ".csv"
    };

    private static readonly string[] PreviewFileNames =
    [
        "preview.jpg", "preview.png", "preview.jpeg", "cover.jpg", "cover.png", "thumb.jpg", "thumb.png"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly ProjectBunnyPipeClient _pipeClient;
    private readonly GameLauncherService _launcher;
    private readonly string _catalogPath;
    private readonly CharacterProfileService _profileService;
    private readonly string? _installedModsDirectory;

    public Dx12ModService(
        ProjectBunnyPipeClient? pipeClient = null,
        GameLauncherService? launcher = null,
        string? characterCatalogPath = null,
        CharacterProfileService? profileService = null,
        string? installedModsDirectory = null)
    {
        _pipeClient = pipeClient ?? new ProjectBunnyPipeClient();
        _launcher = launcher ?? new GameLauncherService();
        _catalogPath = string.IsNullOrWhiteSpace(characterCatalogPath)
            ? AppSettings.DefaultCharacterCatalogPath
            : characterCatalogPath;
        _profileService = profileService ?? new CharacterProfileService();
        _installedModsDirectory = string.IsNullOrWhiteSpace(installedModsDirectory)
            ? null
            : installedModsDirectory.Trim();
    }

    public string? ConfiguredInstalledModsDirectory => _installedModsDirectory;

    public static string ResolveModsRoot(string gameDirectory, string? customModsDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(customModsDirectory))
        {
            return Path.GetFullPath(customModsDirectory.Trim());
        }

        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return string.Empty;
        }

        return Path.Combine(Path.GetFullPath(gameDirectory.Trim()), StoreFolder, "mods");
    }

    public static string BuildIncludePath(string gameDirectory, string iniFullPath)
    {
        var fullGame = Path.GetFullPath(gameDirectory);
        var fullIni = Path.GetFullPath(iniFullPath);
        if (IsPathInside(fullGame, fullIni))
        {
            return D3dxIniParser.ToWindowsIncludePath(Path.GetRelativePath(fullGame, fullIni));
        }

        return D3dxIniParser.ToWindowsIncludePath(fullIni);
    }

    public static bool AreSameDirectory(string? pathA, string? pathB)
    {
        if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB))
        {
            return false;
        }

        var normA = Path.GetFullPath(pathA.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normB = Path.GetFullPath(pathB.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase);
    }

    public static int CountManagedModsInDirectory(string? modsDirectory)
    {
        if (string.IsNullOrWhiteSpace(modsDirectory) || !Directory.Exists(modsDirectory))
        {
            return 0;
        }

        var count = 0;
        try
        {
            foreach (var modDir in Directory.EnumerateDirectories(modsDirectory))
            {
                var identifier = Path.GetFileName(modDir);
                if (ModIdRegex.IsMatch(identifier) && File.Exists(Path.Combine(modDir, InstallRecordName)))
                {
                    count++;
                }
            }
        }
        catch
        {
            // Ignore unreadable directories when counting.
        }

        return count;
    }

    public string GetModsRoot(string gameDirectory) =>
        ResolveModsRoot(gameDirectory, _installedModsDirectory);

    private bool IsManagedOrGamePath(string gameDirectory, string fullPath)
    {
        if (IsPathInside(gameDirectory, fullPath))
        {
            return true;
        }

        var modsRoot = GetModsRoot(gameDirectory);
        return !string.IsNullOrEmpty(modsRoot) && IsPathInside(modsRoot, fullPath);
    }

    public static bool IsSystemManagedInclude(string includePath)
    {
        var norm = D3dxIniParser.NormalizeIncludeKey(includePath);
        return norm == D3dxIniParser.NormalizeIncludeKey(ProbeSkipRelativePath)
            || norm == D3dxIniParser.NormalizeIncludeKey(CoreIniRelativePath);
    }

    public static void EnsureSharedCoreResources(
        string gameDirectory,
        bool mountInD3dxIni = true,
        string? customModsDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return;
        }

        var full = Path.GetFullPath(gameDirectory.Trim());
        if (!Directory.Exists(full))
        {
            return;
        }

        MigrateInstalledModsGlobalShaderHashes(
            full,
            customModsDirectory: customModsDirectory,
            dryRun: false,
            mountInD3dxIni: mountInD3dxIni);
        SanitizeInstalledModsSharedQuadSkips(full, customModsDirectory);
        QuarantineF9ShaderDumpResidue(full);
    }

    private static bool IsSameFileBytes(string path, ReadOnlySpan<byte> expectedBytes)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var existing = File.ReadAllBytes(path);
            return existing.AsSpan().SequenceEqual(expectedBytes);
        }
        catch
        {
            return false;
        }
    }

    internal static bool EnsureSharedCoreFiles(
        string gameDirectory,
        GlobalShaderCatalogService? catalogService = null,
        CharacterProfileService? profileService = null,
        bool dryRun = false)
    {
        var coreDir = Path.Combine(gameDirectory, StoreFolder, CoreFolderName);
        var coreShadersDir = Path.Combine(coreDir, "shaders");
        if (!dryRun)
        {
            Directory.CreateDirectory(coreShadersDir);
        }

        var auxPending = false;
        void WriteAuxOrCheck(string path, byte[] bytes)
        {
            if (dryRun)
            {
                if (!IsSameFileBytes(path, bytes))
                {
                    auxPending = true;
                }
                return;
            }

            WriteIfDifferent(path, bytes);
        }

        WriteAuxOrCheck(
            Path.Combine(coreDir, "FlatNormalMap.dds"),
            Converter.V3ScheduleEmitter.BuildFlatNormalMapDdsBytes());
        WriteAuxOrCheck(
            Path.Combine(coreDir, "EmptyGlowMap.dds"),
            Converter.V3ScheduleEmitter.BuildEmptyGlowMapDdsBytes());

        var utf8NoBom = new UTF8Encoding(false);
        string BuildTtlMaskShader(char channel) =>
            "Texture2D<float4> MaskTex : register(t3);\r\n" +
            "\r\n" +
            "float4 main(float4 uv0 : TEXCOORD0) : SV_Target0\r\n" +
            "{\r\n" +
            "    uint w = 1, h = 1;\r\n" +
            "    MaskTex.GetDimensions(w, h);\r\n" +
            "    float2 uv = frac(uv0.xy);\r\n" +
            "    float2 texel = uv * float2(w, h) - 0.5;\r\n" +
            "    int2 p0 = int2(floor(texel));\r\n" +
            "    float2 f = frac(texel);\r\n" +
            "    int iw = max((int)w, 1);\r\n" +
            "    int ih = max((int)h, 1);\r\n" +
            "    int x0 = ((p0.x % iw) + iw) % iw;\r\n" +
            "    int y0 = ((p0.y % ih) + ih) % ih;\r\n" +
            "    int x1 = (x0 + 1) % iw;\r\n" +
            "    int y1 = (y0 + 1) % ih;\r\n" +
            "    float4 c00 = MaskTex.Load(int3(x0, y0, 0));\r\n" +
            "    float4 c10 = MaskTex.Load(int3(x1, y0, 0));\r\n" +
            "    float4 c01 = MaskTex.Load(int3(x0, y1, 0));\r\n" +
            "    float4 c11 = MaskTex.Load(int3(x1, y1, 0));\r\n" +
            "    float4 c = lerp(lerp(c00, c10, f.x), lerp(c01, c11, f.x), f.y);\r\n" +
            $"    return float4(c.{channel}, 1.0, 0.0, 1.0);\r\n" +
            "}\r\n";

        WriteAuxOrCheck(Path.Combine(coreShadersDir, "pb_ttl_mask_r.hlsl"), utf8NoBom.GetBytes(BuildTtlMaskShader('r')));
        WriteAuxOrCheck(Path.Combine(coreShadersDir, "pb_ttl_mask_g.hlsl"), utf8NoBom.GetBytes(BuildTtlMaskShader('g')));
        WriteAuxOrCheck(Path.Combine(coreShadersDir, "pb_ttl_mask_b.hlsl"), utf8NoBom.GetBytes(BuildTtlMaskShader('b')));
        WriteAuxOrCheck(Path.Combine(coreShadersDir, "pb_ttl_mask_a.hlsl"), utf8NoBom.GetBytes(BuildTtlMaskShader('a')));

        const string ttlCompositeVs =
            "struct VSOut\r\n" +
            "{\r\n" +
            "    float4 pos : SV_POSITION;\r\n" +
            "};\r\n" +
            "\r\n" +
            "VSOut main(uint vid : SV_VertexID)\r\n" +
            "{\r\n" +
            "    VSOut o;\r\n" +
            "    float2 p = float2((vid == 1) ? 3.0 : -1.0, (vid == 2) ? 3.0 : -1.0);\r\n" +
            "    o.pos = float4(p, 0.0, 1.0);\r\n" +
            "    return o;\r\n" +
            "}\r\n";

        const string ttlCompositePs =
            "Texture2D<float4> ColorTex : register(t0);\r\n" +
            "Texture2D<float4> MaskTex  : register(t1);\r\n" +
            "\r\n" +
            "cbuffer Params : register(b0)\r\n" +
            "{\r\n" +
            "    float4 P; // x = alpha, y = mask_invert, z = V, w = threshold\r\n" +
            "};\r\n" +
            "\r\n" +
            "float4 main(float4 pos : SV_POSITION) : SV_Target0\r\n" +
            "{\r\n" +
            "    int3 tc = int3(int2(pos.xy), 0);\r\n" +
            "    float4 m = MaskTex.Load(tc);\r\n" +
            "    if (m.g < 0.5)\r\n" +
            "        discard;\r\n" +
            "    float rawMask = saturate(m.r);\r\n" +
            "    float mask = (P.y >= 0.5) ? (1.0 - rawMask) : rawMask;\r\n" +
            "    float thresh = (P.w > 0.0) ? P.w : 0.999;\r\n" +
            "    float coverage = (mask >= thresh) ? 0.0 : (1.0 - mask) * saturate(P.x);\r\n" +
            "    if (coverage <= 0.0001)\r\n" +
            "        discard;\r\n" +
            "    float4 c = ColorTex.Load(tc);\r\n" +
            "    float v = (P.z > 0.0) ? P.z : 1.0;\r\n" +
            "    return float4(c.rgb * v, coverage);\r\n" +
            "}\r\n";

        WriteAuxOrCheck(Path.Combine(coreShadersDir, "pb_ttl_composite_vs.hlsl"), utf8NoBom.GetBytes(ttlCompositeVs));
        WriteAuxOrCheck(Path.Combine(coreShadersDir, "pb_ttl_composite_ps.hlsl"), utf8NoBom.GetBytes(ttlCompositePs));

        const string rfxCutoutDepthPs =
            "Texture2D<float4> MaskTex : register(t3);\r\n" +
            "\r\n" +
            "float4 main(float4 uv0 : TEXCOORD0) : SV_Target0\r\n" +
            "{\r\n" +
            "    uint w = 1, h = 1;\r\n" +
            "    MaskTex.GetDimensions(w, h);\r\n" +
            "    float2 uv = frac(uv0.xy);\r\n" +
            "    float2 texel = uv * float2(w, h) - 0.5;\r\n" +
            "    int2 p0 = int2(floor(texel));\r\n" +
            "    float2 f = frac(texel);\r\n" +
            "    int iw = max((int)w, 1);\r\n" +
            "    int ih = max((int)h, 1);\r\n" +
            "    int x0 = ((p0.x % iw) + iw) % iw;\r\n" +
            "    int y0 = ((p0.y % ih) + ih) % ih;\r\n" +
            "    int x1 = (x0 + 1) % iw;\r\n" +
            "    int y1 = (y0 + 1) % ih;\r\n" +
            "    float4 c00 = MaskTex.Load(int3(x0, y0, 0));\r\n" +
            "    float4 c10 = MaskTex.Load(int3(x1, y0, 0));\r\n" +
            "    float4 c01 = MaskTex.Load(int3(x0, y1, 0));\r\n" +
            "    float4 c11 = MaskTex.Load(int3(x1, y1, 0));\r\n" +
            "    float4 c = lerp(lerp(c00, c10, f.x), lerp(c01, c11, f.x), f.y);\r\n" +
            "    if (c.a < 0.20)\r\n" +
            "        discard;\r\n" +
            "    return float4(0.0, 0.0, 0.0, 0.0);\r\n" +
            "}\r\n";

        const string rfxGlowCapturePs =
            "Texture2D<float4> GlowTex : register(t3);\r\n" +
            "\r\n" +
            "float4 main(float4 uv0 : TEXCOORD0) : SV_Target0\r\n" +
            "{\r\n" +
            "    uint w = 1, h = 1;\r\n" +
            "    GlowTex.GetDimensions(w, h);\r\n" +
            "    float2 uv = frac(uv0.xy);\r\n" +
            "    float2 texel = uv * float2(w, h) - 0.5;\r\n" +
            "    int2 p0 = int2(floor(texel));\r\n" +
            "    float2 f = frac(texel);\r\n" +
            "    int iw = max((int)w, 1);\r\n" +
            "    int ih = max((int)h, 1);\r\n" +
            "    int x0 = ((p0.x % iw) + iw) % iw;\r\n" +
            "    int y0 = ((p0.y % ih) + ih) % ih;\r\n" +
            "    int x1 = (x0 + 1) % iw;\r\n" +
            "    int y1 = (y0 + 1) % ih;\r\n" +
            "    float4 c00 = GlowTex.Load(int3(x0, y0, 0));\r\n" +
            "    float4 c10 = GlowTex.Load(int3(x1, y0, 0));\r\n" +
            "    float4 c01 = GlowTex.Load(int3(x0, y1, 0));\r\n" +
            "    float4 c11 = GlowTex.Load(int3(x1, y1, 0));\r\n" +
            "    return lerp(lerp(c00, c10, f.x), lerp(c01, c11, f.x), f.y);\r\n" +
            "}\r\n";

        const string rfxGlowCompositePs =
            "Texture2D<float4> GlowTex : register(t0);\r\n" +
            "\r\n" +
            "cbuffer Params : register(b0)\r\n" +
            "{\r\n" +
            "    float4 P; // x = eff_brightness, y = interpolate, z = hue_deg, w = sat_shift_pct\r\n" +
            "};\r\n" +
            "\r\n" +
            "float3 RgbToHsv(float3 c)\r\n" +
            "{\r\n" +
            "    float4 K = float4(0.0, -1.0 / 3.0, 2.0 / 3.0, -1.0);\r\n" +
            "    float4 p = (c.g < c.b) ? float4(c.bg, K.wz) : float4(c.gb, K.xy);\r\n" +
            "    float4 q = (c.r < p.x) ? float4(p.xyw, c.r) : float4(c.r, p.yzx);\r\n" +
            "    float d = q.x - min(q.w, q.y);\r\n" +
            "    float e = 1.0e-7;\r\n" +
            "    return float3(abs(q.z + (q.w - q.y) / (6.0 * d + e)), d / (q.x + e), q.x);\r\n" +
            "}\r\n" +
            "\r\n" +
            "float3 HsvToRgb(float3 c)\r\n" +
            "{\r\n" +
            "    float4 K = float4(1.0, 2.0 / 3.0, 1.0 / 3.0, 3.0);\r\n" +
            "    float3 p = abs(frac(c.xxx + K.xyz) * 6.0 - K.www);\r\n" +
            "    return c.z * lerp(K.xxx, saturate(p - K.xxx), c.y);\r\n" +
            "}\r\n" +
            "\r\n" +
            "float4 main(float4 pos : SV_POSITION) : SV_Target0\r\n" +
            "{\r\n" +
            "    int3 tc = int3(int2(pos.xy), 0);\r\n" +
            "    float4 g = GlowTex.Load(tc);\r\n" +
            "    float a = saturate(g.a);\r\n" +
            "    if (a <= 0.001)\r\n" +
            "        discard;\r\n" +
            "    float3 rgb = max(g.rgb, 0.0);\r\n" +
            "    if (abs(P.z) > 0.01 || abs(P.w) > 0.01)\r\n" +
            "    {\r\n" +
            "        float3 hsv = RgbToHsv(rgb);\r\n" +
            "        hsv.x = frac(hsv.x + P.z / 360.0);\r\n" +
            "        hsv.y = saturate(hsv.y + P.w * 0.01);\r\n" +
            "        rgb = HsvToRgb(hsv);\r\n" +
            "    }\r\n" +
            "    float bright = max(P.x, 0.0);\r\n" +
            "    float interp = saturate(P.y);\r\n" +
            "    float3 glowRgb = rgb * bright;\r\n" +
            "    if (dot(glowRgb, glowRgb) <= 1.0e-7 && interp <= 0.001)\r\n" +
            "        discard;\r\n" +
            "    return float4(glowRgb * a, a * interp);\r\n" +
            "}\r\n";

        string BuildTtlBilinearDiscardShader(string discardCondition) =>
            "Texture2D<float4> MaskTex : register(t3);\r\n" +
            "\r\n" +
            "float4 main(float4 uv0 : TEXCOORD0) : SV_Target0\r\n" +
            "{\r\n" +
            "    uint w = 1, h = 1;\r\n" +
            "    MaskTex.GetDimensions(w, h);\r\n" +
            "    float2 uv = frac(uv0.xy);\r\n" +
            "    float2 texel = uv * float2(w, h) - 0.5;\r\n" +
            "    int2 p0 = int2(floor(texel));\r\n" +
            "    float2 f = frac(texel);\r\n" +
            "    int iw = max((int)w, 1);\r\n" +
            "    int ih = max((int)h, 1);\r\n" +
            "    int x0 = ((p0.x % iw) + iw) % iw;\r\n" +
            "    int y0 = ((p0.y % ih) + ih) % ih;\r\n" +
            "    int x1 = (x0 + 1) % iw;\r\n" +
            "    int y1 = (y0 + 1) % ih;\r\n" +
            "    float4 c00 = MaskTex.Load(int3(x0, y0, 0));\r\n" +
            "    float4 c10 = MaskTex.Load(int3(x1, y0, 0));\r\n" +
            "    float4 c01 = MaskTex.Load(int3(x0, y1, 0));\r\n" +
            "    float4 c11 = MaskTex.Load(int3(x1, y1, 0));\r\n" +
            "    float4 c = lerp(lerp(c00, c10, f.x), lerp(c01, c11, f.x), f.y);\r\n" +
            $"    if ({discardCondition})\r\n" +
            "        discard;\r\n" +
            "    return float4(0.0, 0.0, 0.0, 0.0);\r\n" +
            "}\r\n";

        const string ttlStencilClearPs =
            "float4 main(float4 uv0 : TEXCOORD0) : SV_Target0\r\n" +
            "{\r\n" +
            "    return float4(0.0, 0.0, 0.0, 0.0);\r\n" +
            "}\r\n";

        foreach (var (ch, suffix) in new[] { ('r', "_r"), ('g', "_g"), ('b', "_b"), ('a', "") })
        {
            WriteAuxOrCheck(
                Path.Combine(coreShadersDir, $"pb_ttl_depth_solid{suffix}.hlsl"),
                utf8NoBom.GetBytes(BuildTtlBilinearDiscardShader($"c.{ch} < 0.85")));
            WriteAuxOrCheck(
                Path.Combine(coreShadersDir, $"pb_ttl_depth_mid{suffix}.hlsl"),
                utf8NoBom.GetBytes(BuildTtlBilinearDiscardShader($"c.{ch} < 0.40 || c.{ch} >= 0.85")));
            WriteAuxOrCheck(
                Path.Combine(coreShadersDir, $"pb_ttl_depth_light{suffix}.hlsl"),
                utf8NoBom.GetBytes(BuildTtlBilinearDiscardShader($"c.{ch} < 0.05 || c.{ch} >= 0.40")));
        }

        WriteAuxOrCheck(
            Path.Combine(coreShadersDir, "pb_ttl_cutout_keep_a.hlsl"),
            utf8NoBom.GetBytes(BuildTtlBilinearDiscardShader("c.a < 0.08")));
        WriteAuxOrCheck(
            Path.Combine(coreShadersDir, "pb_ttl_stencil_clear.hlsl"),
            utf8NoBom.GetBytes(ttlStencilClearPs));

        foreach (var ch in new[] { 'r', 'g', 'b', 'a' })
        {
            WriteAuxOrCheck(
                Path.Combine(coreShadersDir, $"pb_ttl_split_solid_{ch}.hlsl"),
                utf8NoBom.GetBytes(BuildTtlBilinearDiscardShader($"c.{ch} < 0.18")));
            WriteAuxOrCheck(
                Path.Combine(coreShadersDir, $"pb_ttl_split_sheer_{ch}.hlsl"),
                utf8NoBom.GetBytes(BuildTtlBilinearDiscardShader($"c.{ch} >= 0.18")));
        }

        WriteAuxOrCheck(Path.Combine(coreShadersDir, "pb_rfx_cutout_depth.hlsl"), utf8NoBom.GetBytes(rfxCutoutDepthPs));
        WriteAuxOrCheck(Path.Combine(coreShadersDir, "pb_rfx_glow_capture.hlsl"), utf8NoBom.GetBytes(rfxGlowCapturePs));
        WriteAuxOrCheck(Path.Combine(coreShadersDir, "pb_rfx_glow_composite_ps.hlsl"), utf8NoBom.GetBytes(rfxGlowCompositePs));

        const string kmcApplyPs =
            "Texture2D<float4> MatcapTex : register(t3);\r\n" +
            "Texture2D<float4> NormalTex : register(t4);\r\n" +
            "Texture2D<float4> MaskTex   : register(t5);\r\n" +
            "Texture1D<float4> IniParams : register(t120);\r\n" +
            "\r\n" +
            "cbuffer UnityGlobalCB : register(b0)\r\n" +
            "{\r\n" +
            "    float4 cb0[122];\r\n" +
            "};\r\n" +
            "\r\n" +
            "float4 SampleBilinearClamp(Texture2D<float4> tex, float2 uv)\r\n" +
            "{\r\n" +
            "    uint w = 1, h = 1;\r\n" +
            "    tex.GetDimensions(w, h);\r\n" +
            "    float2 u = saturate(uv);\r\n" +
            "    float2 texel = u * float2(w, h) - 0.5;\r\n" +
            "    int2 p0 = int2(floor(texel));\r\n" +
            "    float2 f = frac(texel);\r\n" +
            "    int iw = max((int)w, 1);\r\n" +
            "    int ih = max((int)h, 1);\r\n" +
            "    int x0 = clamp(p0.x, 0, iw - 1);\r\n" +
            "    int y0 = clamp(p0.y, 0, ih - 1);\r\n" +
            "    int x1 = min(x0 + 1, iw - 1);\r\n" +
            "    int y1 = min(y0 + 1, ih - 1);\r\n" +
            "    float4 c00 = tex.Load(int3(x0, y0, 0));\r\n" +
            "    float4 c10 = tex.Load(int3(x1, y0, 0));\r\n" +
            "    float4 c01 = tex.Load(int3(x0, y1, 0));\r\n" +
            "    float4 c11 = tex.Load(int3(x1, y1, 0));\r\n" +
            "    return lerp(lerp(c00, c10, f.x), lerp(c01, c11, f.x), f.y);\r\n" +
            "}\r\n" +
            "\r\n" +
            "float4 SampleBilinearWrap(Texture2D<float4> tex, float2 uv)\r\n" +
            "{\r\n" +
            "    uint w = 1, h = 1;\r\n" +
            "    tex.GetDimensions(w, h);\r\n" +
            "    float2 u = frac(uv);\r\n" +
            "    float2 texel = u * float2(w, h) - 0.5;\r\n" +
            "    int2 p0 = int2(floor(texel));\r\n" +
            "    float2 f = frac(texel);\r\n" +
            "    int iw = max((int)w, 1);\r\n" +
            "    int ih = max((int)h, 1);\r\n" +
            "    int x0 = ((p0.x % iw) + iw) % iw;\r\n" +
            "    int y0 = ((p0.y % ih) + ih) % ih;\r\n" +
            "    int x1 = (x0 + 1) % iw;\r\n" +
            "    int y1 = (y0 + 1) % ih;\r\n" +
            "    float4 c00 = tex.Load(int3(x0, y0, 0));\r\n" +
            "    float4 c10 = tex.Load(int3(x1, y0, 0));\r\n" +
            "    float4 c01 = tex.Load(int3(x0, y1, 0));\r\n" +
            "    float4 c11 = tex.Load(int3(x1, y1, 0));\r\n" +
            "    return lerp(lerp(c00, c10, f.x), lerp(c01, c11, f.x), f.y);\r\n" +
            "}\r\n" +
            "\r\n" +
            "float4 main(\r\n" +
            "    float4 svPos   : SV_Position,\r\n" +
            "    float4 uv0     : TEXCOORD0,\r\n" +
            "    float4 tSpaceN : TEXCOORD2,\r\n" +
            "    float4 tSpaceT : TEXCOORD3,\r\n" +
            "    float4 tSpaceB : TEXCOORD4) : SV_Target0\r\n" +
            "{\r\n" +
            "    float4 P0 = IniParams.Load(int2(500, 0)); // x=blendMode, y=opacity, z=strength, w=maskOpacity\r\n" +
            "    float4 P1 = IniParams.Load(int2(501, 0)); // x=hasMask, y=hasNormal\r\n" +
            "    float opacity = saturate(P0.y);\r\n" +
            "    if (opacity <= 0.001)\r\n" +
            "        discard;\r\n" +
            "\r\n" +
            "    float maskVal = 1.0;\r\n" +
            "    if (P1.x > 0.5)\r\n" +
            "    {\r\n" +
            "        float4 m = SampleBilinearWrap(MaskTex, uv0.xy);\r\n" +
            "        float mRaw = (m.a < 0.995) ? (max(m.r, m.g) > 0.005 ? m.r * m.a : m.a) : m.r;\r\n" +
            "        maskVal = lerp(1.0, saturate(mRaw), saturate(P0.w));\r\n" +
            "    }\r\n" +
            "    float alpha = saturate(opacity * maskVal);\r\n" +
            "    if (alpha <= 0.001)\r\n" +
            "        discard;\r\n" +
            "\r\n" +
            "    // ZZZ @toonFragment VS->PS interpolator layout (verified across all 15 ZZZ 3.4 PS DXIL dumps):\r\n" +
            "    //   TEXCOORD2.xyz = World Normal (N),    TEXCOORD2.w = worldPos.x\r\n" +
            "    //   TEXCOORD3.xyz = World Tangent (T),   TEXCOORD3.w = worldPos.y\r\n" +
            "    //   TEXCOORD4.xyz = World Bitangent (B), TEXCOORD4.w = worldPos.z\r\n" +
            "    // Note: keep all PS inputs matched to VS outputs so CompilePsAdaptedToUpstreamStage can adapt every VS variant.\r\n" +
            "    float3 N = tSpaceN.xyz;\r\n" +
            "    float3 T = tSpaceT.xyz;\r\n" +
            "    float3 B = tSpaceB.xyz;\r\n" +
            "    float nLen = dot(N, N);\r\n" +
            "    float3 N_world;\r\n" +
            "    if (nLen > 1.0e-6)\r\n" +
            "    {\r\n" +
            "        N = N * rsqrt(nLen);\r\n" +
            "        if (P1.y > 0.5 && dot(T, T) > 1.0e-6 && dot(B, B) > 1.0e-6)\r\n" +
            "        {\r\n" +
            "            float4 nm = SampleBilinearWrap(NormalTex, uv0.xy);\r\n" +
            "            float2 nxy = saturate(nm.rg) * 2.0 - (256.0 / 255.0);\r\n" +
            "            float nz = sqrt(saturate(1.0 - dot(nxy, nxy)));\r\n" +
            "            float3 nRaw = T * nxy.x + B * nxy.y + N * nz;\r\n" +
            "            float nrLen = dot(nRaw, nRaw);\r\n" +
            "            N_world = nrLen > 1.0e-6 ? nRaw * rsqrt(nrLen) : N;\r\n" +
            "        }\r\n" +
            "        else\r\n" +
            "        {\r\n" +
            "            N_world = N;\r\n" +
            "        }\r\n" +
            "    }\r\n" +
            "    else\r\n" +
            "    {\r\n" +
            "        N_world = float3(0.0, 0.0, 1.0);\r\n" +
            "    }\r\n" +
            "\r\n" +
            "    // Extract column-major unity_MatrixV 3x3 rotation columns across ZZZ 3.4 PS cb0 layouts:\r\n" +
            "    // - Overworld @toonFragment PS (03d28b7e, 1fac259c, 32b7f5e3, d5eaa4e6): MatrixV at cb0[117..119], camPos at cb0[53]\r\n" +
            "    // - Studio / Character Select @toonFragment PS (36b2c3c3, bfff7864):     MatrixV at cb0[119..121], camPos at cb0[55]\r\n" +
            "    float3 c0A = cb0[117].xyz, c1A = cb0[118].xyz, c2A = cb0[119].xyz;\r\n" +
            "    bool validA = abs(dot(c0A, c0A) - 1.0) < 0.05 && abs(dot(c1A, c1A) - 1.0) < 0.05 && abs(dot(c2A, c2A) - 1.0) < 0.05\r\n" +
            "               && abs(dot(c0A, c1A)) < 0.05 && abs(dot(c0A, c2A)) < 0.05 && abs(dot(c1A, c2A)) < 0.05;\r\n" +
            "    float3 c0B = cb0[119].xyz, c1B = cb0[120].xyz, c2B = cb0[121].xyz;\r\n" +
            "    bool validB = abs(dot(c0B, c0B) - 1.0) < 0.05 && abs(dot(c1B, c1B) - 1.0) < 0.05 && abs(dot(c2B, c2B) - 1.0) < 0.05\r\n" +
            "               && abs(dot(c0B, c1B)) < 0.05 && abs(dot(c0B, c2B)) < 0.05 && abs(dot(c1B, c2B)) < 0.05;\r\n" +
            "    float2 nViewXY;\r\n" +
            "    if (validA)\r\n" +
            "    {\r\n" +
            "        nViewXY = N_world.x * c0A.xy + N_world.y * c1A.xy + N_world.z * c2A.xy;\r\n" +
            "    }\r\n" +
            "    else if (validB)\r\n" +
            "    {\r\n" +
            "        nViewXY = N_world.x * c0B.xy + N_world.y * c1B.xy + N_world.z * c2B.xy;\r\n" +
            "    }\r\n" +
            "    else\r\n" +
            "    {\r\n" +
            "        // Smooth camera-position view basis fallback (never use screen-space worldPos derivatives, which cause per-triangle faceting).\r\n" +
            "        float3 wp = float3(tSpaceN.w, tSpaceT.w, tSpaceB.w);\r\n" +
            "        float3 camPos = (dot(cb0[53].xyz, cb0[53].xyz) > 1.0e-4 && abs(cb0[53].w) < 1.5) ? cb0[53].xyz : cb0[55].xyz;\r\n" +
            "        float3 toCam = camPos - wp;\r\n" +
            "        float3 V = dot(toCam, toCam) > 1.0e-6 ? normalize(toCam) : N_world;\r\n" +
            "        float3 worldUp = abs(V.y) < 0.99 ? float3(0.0, 1.0, 0.0) : float3(0.0, 0.0, 1.0);\r\n" +
            "        float3 fR = normalize(cross(worldUp, V));\r\n" +
            "        float3 fU = cross(V, fR);\r\n" +
            "        nViewXY = float2(dot(N_world, fR), dot(N_world, fU));\r\n" +
            "    }\r\n" +
            "\r\n" +
            "    float2 mcUV = saturate(nViewXY * 0.5 + 0.5);\r\n" +
            "    mcUV.y = 1.0 - mcUV.y;\r\n" +
            "    float str = (abs(P0.z) < 1.0e-6) ? 1.0 : max(P0.z, 0.0);\r\n" +
            "    float3 mcCol = max(SampleBilinearClamp(MatcapTex, mcUV).rgb, 0.0) * str;\r\n" +
            "\r\n" +
            "    // KatMatcapFX blend modes:\r\n" +
            "    //   0 = Normal:   lerp(Dst, mcCol, alpha)       -> blend[0] = add one inv_src_alpha, ret = (mcCol*alpha, alpha)\r\n" +
            "    //   1 = Add:      Dst + mcCol * alpha           -> blend[0] = add one inv_src_alpha, ret = (mcCol*alpha, 0)\r\n" +
            "    //   2 = Screen:   Dst + (mcCol*alpha)*(1 - Dst) -> blend[0] = add inv_dest_color one, ret = (saturate(mcCol*alpha), 0)\r\n" +
            "    //   3 = Multiply: Dst * lerp(1, mcCol, alpha)   -> blend[0] = add zero src_color, ret = (lerp(1, mcCol, alpha), 1)\r\n" +
            "    if (P0.x >= 2.5)\r\n" +
            "    {\r\n" +
            "        return float4(max(lerp(float3(1.0, 1.0, 1.0), mcCol, alpha), 0.0), 1.0);\r\n" +
            "    }\r\n" +
            "    if (P0.x >= 1.5)\r\n" +
            "    {\r\n" +
            "        return float4(saturate(mcCol * alpha), 0.0);\r\n" +
            "    }\r\n" +
            "    if (P0.x >= 0.5)\r\n" +
            "    {\r\n" +
            "        return float4(mcCol * alpha, 0.0);\r\n" +
            "    }\r\n" +
            "    return float4(mcCol * alpha, alpha);\r\n" +
            "}\r\n";
        WriteAuxOrCheck(Path.Combine(coreShadersDir, "pb_kmc_apply.hlsl"), utf8NoBom.GetBytes(kmcApplyPs));

        const string ttlDrawDispatchLines =
            "if $ttl_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $ttl_count > 0\r\n" +
            "    drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "endif\r\n";

        const string zeroWriteMasksAll8 =
            "blend[0] = disable\r\n" +
            "write_mask[0] = 0\r\n" +
            "write_mask[1] = 0\r\n" +
            "write_mask[2] = 0\r\n" +
            "write_mask[3] = 0\r\n" +
            "write_mask[4] = 0\r\n" +
            "write_mask[5] = 0\r\n" +
            "write_mask[6] = 0\r\n" +
            "write_mask[7] = 0\r\n";

        static string BuildTtlMaskPassSection(
            string sectionName,
            string psRelPath,
            bool deferEndRenderPass,
            string depthWriteMask,
            string? stencilFaceOp = null,
            bool disableDepth = false) =>
            $"[{sectionName}]\r\n" +
            "scope = caller\r\n" +
            (deferEndRenderPass ? "defer = end_render_pass\r\n" : string.Empty) +
            $"ps = {psRelPath}\r\n" +
            (disableDepth ? "depth_enable = false\r\n" : string.Empty) +
            $"depth_write_mask = {depthWriteMask}\r\n" +
            (stencilFaceOp is not null
                ? "stencil_enable = true\r\n" +
                  "stencil_read_mask = 0x40\r\n" +
                  "stencil_write_mask = 0x40\r\n" +
                  "stencil_ref = 64\r\n" +
                  $"stencil_front = {stencilFaceOp}\r\n" +
                  $"stencil_back = {stencilFaceOp}\r\n"
                : string.Empty) +
            zeroWriteMasksAll8 +
            ttlDrawDispatchLines +
            "\r\n";

        var extraTtlShaderSections = new StringBuilder();
        foreach (var (idx, ch) in new[] { (0, 'r'), (1, 'g'), (2, 'b') })
        {
            extraTtlShaderSections.Append(BuildTtlMaskPassSection(
                $"CustomShaderTTLDepthSolid{idx}",
                $"shaders\\pb_ttl_depth_solid_{ch}.hlsl",
                deferEndRenderPass: false,
                depthWriteMask: "all"));
            extraTtlShaderSections.Append(BuildTtlMaskPassSection(
                $"CustomShaderTTLDepthMid{idx}",
                $"shaders\\pb_ttl_depth_mid_{ch}.hlsl",
                deferEndRenderPass: true,
                depthWriteMask: "zero",
                stencilFaceOp: "always replace keep keep"));
            extraTtlShaderSections.Append(BuildTtlMaskPassSection(
                $"CustomShaderTTLDepthLight{idx}",
                $"shaders\\pb_ttl_depth_light_{ch}.hlsl",
                deferEndRenderPass: true,
                depthWriteMask: "zero",
                stencilFaceOp: "always replace keep keep"));
        }

        extraTtlShaderSections.Append(BuildTtlMaskPassSection(
            "CustomShaderTTLSplitCutoutStencil",
            "shaders\\pb_ttl_cutout_keep_a.hlsl",
            deferEndRenderPass: false,
            depthWriteMask: "zero",
            stencilFaceOp: "always replace keep keep"));
        extraTtlShaderSections.Append(BuildTtlMaskPassSection(
            "CustomShaderTTLSplitClearStencil",
            "shaders\\pb_ttl_stencil_clear.hlsl",
            deferEndRenderPass: false,
            depthWriteMask: "zero",
            stencilFaceOp: "always zero zero zero",
            disableDepth: true));
        extraTtlShaderSections.Append(BuildTtlMaskPassSection(
            "CustomShaderTTLSplitCutoutDeferred",
            "shaders\\pb_ttl_cutout_keep_a.hlsl",
            deferEndRenderPass: true,
            depthWriteMask: "zero",
            stencilFaceOp: "always replace keep keep"));

        foreach (var (idx, ch) in new[] { (0, 'r'), (1, 'g'), (2, 'b'), (3, 'a') })
        {
            extraTtlShaderSections.Append(BuildTtlMaskPassSection(
                $"CustomShaderTTLSplitSolidDepth{idx}",
                $"shaders\\pb_ttl_split_solid_{ch}.hlsl",
                deferEndRenderPass: false,
                depthWriteMask: "all"));
            extraTtlShaderSections.Append(BuildTtlMaskPassSection(
                $"CustomShaderTTLSplitSolidDepthMasked{idx}",
                $"shaders\\pb_ttl_split_solid_{ch}.hlsl",
                deferEndRenderPass: false,
                depthWriteMask: "all",
                stencilFaceOp: "equal zero keep keep"));
            extraTtlShaderSections.Append(BuildTtlMaskPassSection(
                $"CustomShaderTTLSplitClearSolidDeferred{idx}",
                $"shaders\\pb_ttl_split_solid_{ch}.hlsl",
                deferEndRenderPass: true,
                depthWriteMask: "zero",
                stencilFaceOp: "equal zero keep keep"));
            extraTtlShaderSections.Append(BuildTtlMaskPassSection(
                $"CustomShaderTTLSplitSheerDeferred{idx}",
                $"shaders\\pb_ttl_split_sheer_{ch}.hlsl",
                deferEndRenderPass: true,
                depthWriteMask: "zero",
                stencilFaceOp: "always replace keep keep"));
        }

        extraTtlShaderSections.Append(
            "[CustomShaderTTLBlendSheer]\r\n" +
            "scope = caller\r\n" +
            "defer = end_render_pass\r\n" +
            "depth_write_mask = zero\r\n" +
            "stencil_enable = true\r\n" +
            "stencil_read_mask = 0x40\r\n" +
            "stencil_write_mask = 0x40\r\n" +
            "stencil_ref = 64\r\n" +
            "stencil_front = equal zero keep keep\r\n" +
            "stencil_back = equal zero keep keep\r\n" +
            "blend[0] = add blend_factor inv_blend_factor\r\n" +
            "alpha[0] = add zero one\r\n" +
            "write_mask[1] = 0\r\n" +
            "write_mask[2] = 0\r\n" +
            "write_mask[3] = 0\r\n" +
            "blend_factor[0] = $ttl_alpha\r\n" +
            "blend_factor[1] = $ttl_alpha\r\n" +
            "blend_factor[2] = $ttl_alpha\r\n" +
            "blend_factor[3] = $ttl_alpha\r\n" +
            ttlDrawDispatchLines +
            "\r\n");

        static string BuildChannelDispatchIfChain(string indent, string prefix, string ch3FallbackName) =>
            $"{indent}if $ttl_mask_channel == 0\r\n" +
            $"{indent}    run = CustomShader\\PB\\{prefix}0\r\n" +
            $"{indent}elif $ttl_mask_channel == 1\r\n" +
            $"{indent}    run = CustomShader\\PB\\{prefix}1\r\n" +
            $"{indent}elif $ttl_mask_channel == 2\r\n" +
            $"{indent}    run = CustomShader\\PB\\{prefix}2\r\n" +
            $"{indent}else\r\n" +
            $"{indent}    run = CustomShader\\PB\\{ch3FallbackName}\r\n" +
            $"{indent}endif\r\n";

        static string BuildRestoreT3Lines(string indent) =>
            $"{indent}if Resource\\PB\\CurrentDiffuse->width > 0\r\n" +
            $"{indent}    ps-t3 = ref Resource\\PB\\CurrentDiffuse\r\n" +
            $"{indent}else\r\n" +
            $"{indent}    ps-t3 = ref Resource\\PB\\TTLSavedT3\r\n" +
            $"{indent}endif\r\n";

        var effectiveCatalogSvc = catalogService ?? GlobalShaderCatalogService.Default;
        var effectiveCatalog = effectiveCatalogSvc.LoadEffectiveCatalog();
        IReadOnlyList<CharacterProfile>? extraProfiles = null;
        if (profileService is not null)
        {
            try
            {
                extraProfiles = profileService.LoadAllProfiles();
            }
            catch
            {
                // Fall back to shader-catalog.json entries only.
            }
        }

        var globalPsFilters = GlobalShaderCatalogService.BuildGlobalPixelShaderFilters(
            effectiveCatalog,
            extraProfiles,
            out _);
        var globalPsFilterSb = new StringBuilder();
        if (globalPsFilters.Count > 0)
        {
            globalPsFilterSb.Append("; Auto-managed Global ZZZ Character PS Filters (SSOT via shader-catalog.json)\r\n");
            foreach (var pf in globalPsFilters)
            {
                globalPsFilterSb.Append('[').Append(pf.SectionName).Append("]\r\n");
                globalPsFilterSb.Append("hash = ").Append(pf.ShaderHash).Append("\r\n");
                globalPsFilterSb.Append("allow_duplicate_hash = true\r\n");
                globalPsFilterSb.Append("filter_index = ").Append(pf.FilterIndex).Append("\r\n\r\n");
            }
        }

        // Allow 1:1, 2:1, and 1:2 character UV atlases (e.g. Grace BodyA 2048x1024 / 4096x2048) while still
        // rejecting 16:9/21:9 screen-space RenderTargets (1920x1080, 2560x1440, 3840x2160) and 1D/LUT textures (256x4).
        // Once an earlier sub-draw in the same draw has already bound a mod Diffuse (`CurrentDiffuse->width > 0`),
        // also allow small square mod textures (>=4x4, e.g. 16x16 Black.dds / 16x16 FlatNormal.dds) to be overwritten
        // by subsequent sub-draws (`CommandListSkin` after `CommandListLatex`).
        static string CharTexDimGuard(int s) =>
            $"((ps-t{s}->width >= 64 && ps-t{s}->height >= 64) || (Resource\\PB\\CurrentDiffuse->width > 0 && ps-t{s}->width >= 4 && ps-t{s}->height >= 4)) && (ps-t{s}->width == ps-t{s}->height || ps-t{s}->width == ps-t{s}->height * 2 || ps-t{s}->height == ps-t{s}->width * 2)";

        static string BuildGlowMapRoutingBlock(int firstSlot, int lastSlot)
        {
            var sb = new StringBuilder();
            sb.Append("                    if Resource\\PB\\GlowMap->width > 0\r\n");
            sb.Append("                        if Resource\\PB\\GlowMap->width <= 4\r\n");
            for (var s = firstSlot; s <= lastSlot; s++)
            {
                sb.Append($"                            if {CharTexDimGuard(s)} && ps-t{s}->array == 1 && (ps-t{s}->format == 99 || ps-t{s}->format == 72 || ps-t{s}->format == 71)\r\n");
                sb.Append($"                                ps-t{s} = ref Resource\\PB\\GlowMap unless_null\r\n");
                sb.Append("                            endif\r\n");
            }
            sb.Append("                        elif Resource\\PB\\GlowMap->format == 72 || Resource\\PB\\GlowMap->format == 71\r\n");
            for (var s = firstSlot; s <= lastSlot; s++)
            {
                var kw = s == firstSlot ? "if" : "elif";
                sb.Append($"                            {kw} {CharTexDimGuard(s)} && ps-t{s}->array == 1 && (ps-t{s}->format == 72 || ps-t{s}->format == 71)\r\n");
                sb.Append($"                                ps-t{s} = ref Resource\\PB\\GlowMap unless_null\r\n");
            }
            sb.Append("                            endif\r\n");
            sb.Append("                        else\r\n");
            for (var s = firstSlot; s <= lastSlot; s++)
            {
                var kw = s == firstSlot ? "if" : "elif";
                sb.Append($"                            {kw} {CharTexDimGuard(s)} && ps-t{s}->array == 1 && ps-t{s}->format == Resource\\PB\\GlowMap->format && (ps-t{s}->format == 99 || ps-t{s}->format == 72 || ps-t{s}->format == 71)\r\n");
                sb.Append($"                                ps-t{s} = ref Resource\\PB\\GlowMap unless_null\r\n");
            }
            sb.Append("                            endif\r\n");
            sb.Append("                        endif\r\n");
            sb.Append("                    endif\r\n");
            return sb.ToString();
        }

        var coreIniContent =
            "; Project Bunny DX12 Shared Core Resources & Dynamic Texture Slot Router (auto-managed by ProjectBunny Mod Manager)\r\n" +
            "namespace = PB\r\n" +
            "\r\n" +
            "[Constants]\r\n" +
            "global $ttl_enabled = 1\r\n" +
            "global $pb_is_color_pass = 0\r\n" +
            "global $pb_is_outline_pass = 0\r\n" +
            "global $censor_hint = -1\r\n" +
            "global $skip_lightmap = 0\r\n" +
            "global $ttl_alpha = 0.5\r\n" +
            "global $ttl_count = 0\r\n" +
            "global $ttl_start = 0\r\n" +
            "global $ttl_base = 0\r\n" +
            "global $ttl_auto = 0\r\n" +
            "global $ttl_has_mask = 0\r\n" +
            "global $ttl_has_cutout = 0\r\n" +
            "global $ttl_split_sheer = 0\r\n" +
            "global $ttl_mask_channel = 0\r\n" +
            "global $ttl_mask_invert = 0\r\n" +
            "global $ttl_v = 1.0\r\n" +
            "global $ttl_threshold = 0.999\r\n" +
            "global $ttl_mid_alpha = 0.65\r\n" +
            "global $ttl_light_alpha = 0.30\r\n" +
            "global $rfx_pending_has_fx = 0\r\n" +
            "global $rfx_pending_has_glow = 0\r\n" +
            "global $rfx_pending_brightness = 1.0\r\n" +
            "global $rfx_pending_interpolate = 0.0\r\n" +
            "global $rfx_pending_h = 0.0\r\n" +
            "global $rfx_pending_s = 0.0\r\n" +
            "global $rfx_pending_v = 0.0\r\n" +
            "global $rfx_active = 0\r\n" +
            "global $rfx_drawn_since_run = 0\r\n" +
            "global $rfx_draw_mode = -1\r\n" +
            "global $rfx_glow_dirty = 0\r\n" +
            "global $rfx_has_fx = 0\r\n" +
            "global $rfx_has_glow = 0\r\n" +
            "global $rfx_eff_brightness = 1.0\r\n" +
            "global $rfx_interpolate = 0.0\r\n" +
            "global $rfx_h = 0.0\r\n" +
            "global $rfx_s = 0.0\r\n" +
            "global $rfx_count = 0\r\n" +
            "global $rfx_start = 0\r\n" +
            "global $rfx_base = 0\r\n" +
            "global $rfx_auto = 0\r\n" +
            "global $rfx_cutout_ready = 0\r\n" +
            "global $kmc_blend1 = 1.0\r\n" +
            "global $kmc_op1 = 0.0\r\n" +
            "global $kmc_str1 = 1.0\r\n" +
            "global $kmc_mask_op1 = 1.0\r\n" +
            "global $kmc_blend2 = 1.0\r\n" +
            "global $kmc_op2 = 0.0\r\n" +
            "global $kmc_str2 = 1.0\r\n" +
            "global $kmc_mask_op2 = 1.0\r\n" +
            "global $kmc_blend3 = 1.0\r\n" +
            "global $kmc_op3 = 0.0\r\n" +
            "global $kmc_str3 = 1.0\r\n" +
            "global $kmc_mask_op3 = 1.0\r\n" +
            "global $kmc_active = 0\r\n" +
            "global $kmc_count = 0\r\n" +
            "global $kmc_start = 0\r\n" +
            "global $kmc_base = 0\r\n" +
            "global $kmc_auto = 0\r\n" +
            "\r\n" +
            "[ShaderRegex_ArmDrawChain]\r\n" +
            "shader_model = ps_6_0\r\n" +
            "CheckTextureOverride = ib\r\n" +
            "\r\n" +
            globalPsFilterSb.ToString() +
            "[ResourceFlatNormalMap]\r\n" +
            "filename = FlatNormalMap.dds\r\n" +
            "\r\n" +
            "[ResourceEmptyGlowMap]\r\n" +
            "filename = EmptyGlowMap.dds\r\n" +
            "\r\n" +
            "[ResourceDiffuse]\r\n" +
            "alias_scope = draw\r\n" +
            "\r\n" +
            "[ResourceCurrentDiffuse]\r\n" +
            "alias_scope = draw\r\n" +
            "\r\n" +
            "[ResourceNormalMap]\r\n" +
            "alias_scope = draw\r\n" +
            "\r\n" +
            "[ResourceLightMap]\r\n" +
            "alias_scope = draw\r\n" +
            "\r\n" +
            "[ResourceMaterialMap]\r\n" +
            "alias_scope = draw\r\n" +
            "\r\n" +
            "[ResourceGlowMap]\r\n" +
            "alias_scope = draw\r\n" +
            "\r\n" +
            "[ResourceTTLMaskTex]\r\n" +
            "alias_scope = draw\r\n" +
            "\r\n" +
            "[ResourceTTLCutoutTex]\r\n" +
            "alias_scope = draw\r\n" +
            "\r\n" +
            "[ResourceTTLSavedT3]\r\n" +
            "\r\n" +
            "[ResourceTTLColor]\r\n" +
            "bind_flags = render_target\r\n" +
            "format = DXGI_FORMAT_R16G16B16A16_FLOAT\r\n" +
            "\r\n" +
            "[ResourceTTLMask]\r\n" +
            "bind_flags = render_target\r\n" +
            "format = DXGI_FORMAT_R8G8B8A8_UNORM\r\n" +
            "\r\n" +
            "[ResourceRFXPendingMask]\r\n" +
            "alias_scope = draw\r\n" +
            "\r\n" +
            "[ResourceRFXPendingGlow]\r\n" +
            "alias_scope = draw\r\n" +
            "\r\n" +
            "[ResourceRFXMaskTex]\r\n" +
            "alias_scope = draw\r\n" +
            "\r\n" +
            "[ResourceRFXGlowTex]\r\n" +
            "alias_scope = draw\r\n" +
            "\r\n" +
            "[ResourceRFXSavedT3]\r\n" +
            "\r\n" +
            "[ResourceRFXGlow]\r\n" +
            "bind_flags = render_target\r\n" +
            "format = DXGI_FORMAT_R16G16B16A16_FLOAT\r\n" +
            "\r\n" +
            "[ResourceKMCMc1]\r\n" +
            "\r\n" +
            "[ResourceKMCMask1]\r\n" +
            "\r\n" +
            "[ResourceKMCMc2]\r\n" +
            "\r\n" +
            "[ResourceKMCMask2]\r\n" +
            "\r\n" +
            "[ResourceKMCMc3]\r\n" +
            "\r\n" +
            "[ResourceKMCMask3]\r\n" +
            "\r\n" +
            "[ResourceKMCSavedT3]\r\n" +
            "\r\n" +
            "[ResourceKMCSavedT5]\r\n" +
            "\r\n" +
            "[CommandListSetTextures]\r\n" +
            "if $rfx_active == 1\r\n" +
            "    if $rfx_drawn_since_run == 1\r\n" +
            "        run = CommandList\\PB\\RFXReset\r\n" +
            "    endif\r\n" +
            "endif\r\n" +
            "$pb_is_color_pass = 0\r\n" +
            "$pb_is_outline_pass = 0\r\n" +
            "if ps == 2\r\n" +
            "    $pb_is_outline_pass = 1\r\n" +
            "    if Resource\\PB\\Diffuse->width > 0\r\n" +
            "        if ps-t2->width > 0 && ps-t2->format != 41 && ps-t2->format != 53 && ps-t2->format != 54 && ps-t2->format != 56\r\n" +
            "            ps-t2 = ref Resource\\PB\\Diffuse unless_null\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "    if $skip_lightmap == 0 && Resource\\PB\\LightMap->width > 0\r\n" +
            "        if ps-t3->width > 0 && ps-t3->format != 41 && ps-t3->format != 53 && ps-t3->format != 54 && ps-t3->format != 56\r\n" +
            "            ps-t3 = ref Resource\\PB\\LightMap unless_null\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "    if Resource\\PB\\MaterialMap->width > 0\r\n" +
            "        if ps-t4->width > 0 && (ps-t4->format == 98 || ps-t4->format == 71 || ps-t4->format == 77 || ps-t4->format == 28)\r\n" +
            "            ps-t4 = ref Resource\\PB\\MaterialMap unless_null\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "elif ps == 4\r\n" +
            "    $pb_is_outline_pass = 1\r\n" +
            "    if Resource\\PB\\Diffuse->width > 0\r\n" +
            "        if ps-t2->width > 0\r\n" +
            "            ps-t2 = ref Resource\\PB\\Diffuse unless_null\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "elif ps == 3\r\n" +
            "    $pb_is_color_pass = 1\r\n" +
            "    ps-t3 = ref Resource\\PB\\Diffuse unless_null\r\n" +
            "    if Resource\\PB\\Diffuse->width > 0\r\n" +
            "        Resource\\PB\\CurrentDiffuse = ref Resource\\PB\\Diffuse\r\n" +
            "    endif\r\n" +
            "    if Resource\\PB\\NormalMap->width > 0\r\n" +
            "        if ps-t4->width > 0\r\n" +
            "            ps-t4 = ref Resource\\PB\\NormalMap unless_null\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "elif ps-t3->width > 0 && ps-t4->format == 10 && (ps-t4->height == 256 || ps-t4->height == 128)\r\n" +
            "    $pb_is_color_pass = 1\r\n" +
            "    ps-t3 = ref Resource\\PB\\Diffuse unless_null\r\n" +
            "    if Resource\\PB\\Diffuse->width > 0\r\n" +
            "        Resource\\PB\\CurrentDiffuse = ref Resource\\PB\\Diffuse\r\n" +
            "    endif\r\n" +
            "    if Resource\\PB\\NormalMap->width > 0\r\n" +
            "        ps-t4 = ref Resource\\PB\\NormalMap unless_null\r\n" +
            "    endif\r\n" +
            "elif Resource\\PB\\CurrentDiffuse->width == 0 && (ps-t4->format == 53 || ps-t4->format == 54 || ps-t4->format == 56) && ps-t3->format != 99 && ps-t3->format != 72 && ps-t3->format != 28 && ps-t3->format != 29\r\n" +
            "    $pb_is_outline_pass = 1\r\n" +
            "    if Resource\\PB\\Diffuse->width > 0\r\n" +
            "        if ps-t2->width > 0\r\n" +
            "            ps-t2 = ref Resource\\PB\\Diffuse unless_null\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "    if $skip_lightmap == 0 && Resource\\PB\\LightMap->width > 0\r\n" +
            "        if ps-t3->width > 0\r\n" +
            "            ps-t3 = ref Resource\\PB\\LightMap unless_null\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "elif Resource\\PB\\CurrentDiffuse->width == 0 && (ps-t5->format == 53 || ps-t5->format == 54 || ps-t5->format == 56) && ps-t4->format != 28 && ps-t4->format != 10 && ps-t3->format != 99 && ps-t3->format != 72 && ps-t3->format != 28 && ps-t3->format != 29\r\n" +
            "    $pb_is_outline_pass = 1\r\n" +
            "    if Resource\\PB\\Diffuse->width > 0\r\n" +
            "        if ps-t2->width > 0\r\n" +
            "            ps-t2 = ref Resource\\PB\\Diffuse unless_null\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "    if $skip_lightmap == 0 && Resource\\PB\\LightMap->width > 0\r\n" +
            "        if ps-t3->width > 0\r\n" +
            "            ps-t3 = ref Resource\\PB\\LightMap unless_null\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            $"elif Resource\\PB\\CurrentDiffuse->width == 0 && (ps-t6->format == 41 || ps-t6->format == 53 || ps-t6->format == 54 || ps-t6->format == 56) && {CharTexDimGuard(2)} && (ps-t2->format == 99 || ps-t2->format == 72 || ps-t2->format == 78 || ps-t2->format == 29 || ps-t2->format == 10) && ps-t3->format != 99 && ps-t3->format != 72 && ps-t3->format != 28 && ps-t3->format != 29\r\n" +
            "    $pb_is_outline_pass = 1\r\n" +
            "    if Resource\\PB\\Diffuse->width > 0\r\n" +
            "        ps-t2 = ref Resource\\PB\\Diffuse unless_null\r\n" +
            "    endif\r\n" +
            "    if $skip_lightmap == 0 && Resource\\PB\\LightMap->width > 0 && ps-t3->width > 0\r\n" +
            "        ps-t3 = ref Resource\\PB\\LightMap unless_null\r\n" +
            "    endif\r\n" +
            "    if Resource\\PB\\MaterialMap->width > 0 && ps-t4->width > 0\r\n" +
            "        ps-t4 = ref Resource\\PB\\MaterialMap unless_null\r\n" +
            "    endif\r\n" +
            "elif Resource\\PB\\CurrentDiffuse->width == 0 && ps-t4->width == 0 && ps-t2->format == 99\r\n" +
            "    $pb_is_outline_pass = 1\r\n" +
            "    if Resource\\PB\\Diffuse->width > 0\r\n" +
            "        ps-t2 = ref Resource\\PB\\Diffuse unless_null\r\n" +
            "    endif\r\n" +
            "elif ps-t3->width > 0\r\n" +
            "    if ps-t4->width > 0\r\n" +
            "        if ps-t5->width > 0\r\n" +
            "            if ps-t6->width > 0\r\n" +
            "                $pb_is_color_pass = 1\r\n" +
            "                local $pb_censor = 0\r\n" +
            "                if $censor_hint == 0\r\n" +
            "                    $pb_censor = 0\r\n" +
            "                elif $censor_hint == 1\r\n" +
            "                    $pb_censor = 1\r\n" +
            "                elif ps-t5->format == 29\r\n" +
            "                    if ps-t5->height == 4\r\n" +
            "                        $pb_censor = 1\r\n" +
            "                    endif\r\n" +
            "                elif ps-t5->format == 99\r\n" +
            $"                    if {CharTexDimGuard(7)} && ps-t7->array == 1 && (ps-t7->format == 98 || ps-t7->format == 71 || ps-t7->format == 77 || ps-t7->format == 28)\r\n" +
            "                        $pb_censor = 1\r\n" +
            "                    endif\r\n" +
            "                endif\r\n" +
            "\r\n" +
            "                ps-t3 = ref Resource\\PB\\Diffuse unless_null\r\n" +
            "                if Resource\\PB\\Diffuse->width > 0\r\n" +
            "                    Resource\\PB\\CurrentDiffuse = ref Resource\\PB\\Diffuse\r\n" +
            "                endif\r\n" +
            "                if Resource\\PB\\NormalMap->width > 0\r\n" +
            "                    if ps-t4->format != 53 && ps-t4->format != 54 && ps-t4->format != 56\r\n" +
            "                        ps-t4 = ref Resource\\PB\\NormalMap unless_null\r\n" +
            "                    endif\r\n" +
            "                elif Resource\\PB\\Diffuse->width > 0\r\n" +
            "                    if ps-t4->format == 28\r\n" +
            "                        ps-t4 = ref Resource\\PB\\FlatNormalMap\r\n" +
            "                    endif\r\n" +
            "                endif\r\n" +
            "\r\n" +
            "                if $pb_censor == 1\r\n" +
            "                    if $skip_lightmap == 1\r\n" +
            $"                        if {CharTexDimGuard(6)} && ps-t6->array == 1 && (ps-t6->format == 99 || ps-t6->format == 72 || ps-t6->format == 78 || ps-t6->format == 29)\r\n" +
            "                            ps-t6 = ref Resource\\PB\\Diffuse unless_null\r\n" +
            "                        endif\r\n" +
            "                    else\r\n" +
            "                        ps-t6 = ref Resource\\PB\\LightMap unless_null\r\n" +
            "                    endif\r\n" +
            "                    ps-t7 = ref Resource\\PB\\MaterialMap unless_null\r\n" +
            BuildGlowMapRoutingBlock(8, 15) +
            "                else\r\n" +
            "                    if $skip_lightmap == 1\r\n" +
            $"                        if {CharTexDimGuard(5)} && ps-t5->array == 1 && (ps-t5->format == 99 || ps-t5->format == 72 || ps-t5->format == 78 || ps-t5->format == 29)\r\n" +
            "                            ps-t5 = ref Resource\\PB\\Diffuse unless_null\r\n" +
            "                        endif\r\n" +
            "                    elif ps-t5->format != 53 && ps-t5->format != 54 && ps-t5->format != 56\r\n" +
            "                        ps-t5 = ref Resource\\PB\\LightMap unless_null\r\n" +
            "                    endif\r\n" +
            "                    if ps-t6->format != 53 && ps-t6->format != 54 && ps-t6->format != 56\r\n" +
            "                        ps-t6 = ref Resource\\PB\\MaterialMap unless_null\r\n" +
            "                    endif\r\n" +
            BuildGlowMapRoutingBlock(7, 14) +
            "                endif\r\n" +
            "            endif\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "    if $pb_is_color_pass == 0\r\n" +
            "        if ps == 3\r\n" +
            "            $pb_is_color_pass = 1\r\n" +
            "            ps-t3 = ref Resource\\PB\\Diffuse unless_null\r\n" +
            "            if Resource\\PB\\Diffuse->width > 0\r\n" +
            "                Resource\\PB\\CurrentDiffuse = ref Resource\\PB\\Diffuse\r\n" +
            "            endif\r\n" +
            "        else\r\n" +
            $"            if {CharTexDimGuard(3)} && ps-t3->array == 1 && (ps-t3->format == 99 || ps-t3->format == 72 || ps-t3->format == 78 || ps-t3->format == 29 || ps-t3->format == 10)\r\n" +
            "                $pb_is_color_pass = 1\r\n" +
            "                ps-t3 = ref Resource\\PB\\Diffuse unless_null\r\n" +
            "                if Resource\\PB\\Diffuse->width > 0\r\n" +
            "                    Resource\\PB\\CurrentDiffuse = ref Resource\\PB\\Diffuse\r\n" +
            "                endif\r\n" +
            $"                if Resource\\PB\\NormalMap->width > 0 && {CharTexDimGuard(4)} && ps-t4->format != 53 && ps-t4->format != 54 && ps-t4->format != 56\r\n" +
            "                    ps-t4 = ref Resource\\PB\\NormalMap unless_null\r\n" +
            "                endif\r\n" +
            $"                if $skip_lightmap == 0 && Resource\\PB\\LightMap->width > 0 && {CharTexDimGuard(5)} && ps-t5->format != 53 && ps-t5->format != 54 && ps-t5->format != 56\r\n" +
            "                    ps-t5 = ref Resource\\PB\\LightMap unless_null\r\n" +
            "                endif\r\n" +
            $"                if Resource\\PB\\MaterialMap->width > 0 && {CharTexDimGuard(6)} && ps-t6->format != 53 && ps-t6->format != 54 && ps-t6->format != 56\r\n" +
            "                    ps-t6 = ref Resource\\PB\\MaterialMap unless_null\r\n" +
            "                endif\r\n" +
            $"            elif {CharTexDimGuard(2)} && ps-t2->array == 1 && (ps-t2->format == 99 || ps-t2->format == 72 || ps-t2->format == 78 || ps-t2->format == 29 || ps-t2->format == 10)\r\n" +
            "                if ps-t3->format != 41 && ps-t3->format != 53\r\n" +
            "                    $pb_is_outline_pass = 1\r\n" +
            "                    ps-t2 = ref Resource\\PB\\Diffuse unless_null\r\n" +
            "                    if $skip_lightmap == 0\r\n" +
            "                        ps-t3 = ref Resource\\PB\\LightMap unless_null\r\n" +
            "                    endif\r\n" +
            "                    if ps-t4->width > 0 && (ps-t4->format == 98 || ps-t4->format == 71 || ps-t4->format == 77 || ps-t4->format == 28)\r\n" +
            "                        ps-t4 = ref Resource\\PB\\MaterialMap unless_null\r\n" +
            "                    endif\r\n" +
            "                endif\r\n" +
            "            endif\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "endif\r\n" +
            "Resource\\PB\\Diffuse = null\r\n" +
            "Resource\\PB\\NormalMap = null\r\n" +
            "Resource\\PB\\LightMap = null\r\n" +
            "Resource\\PB\\MaterialMap = null\r\n" +
            "Resource\\PB\\GlowMap = null\r\n" +
            "$censor_hint = -1\r\n" +
            "\r\n" +
            "[CustomShaderTTLBlend]\r\n" +
            "scope = caller\r\n" +
            "blend[0] = add blend_factor inv_blend_factor\r\n" +
            "alpha[0] = add blend_factor inv_blend_factor\r\n" +
            "blend[1] = add blend_factor inv_blend_factor\r\n" +
            "alpha[1] = add blend_factor inv_blend_factor\r\n" +
            "write_mask[2] = 0\r\n" +
            "write_mask[3] = 0\r\n" +
            "blend_factor[0] = $ttl_alpha\r\n" +
            "blend_factor[1] = $ttl_alpha\r\n" +
            "blend_factor[2] = $ttl_alpha\r\n" +
            "blend_factor[3] = $ttl_alpha\r\n" +
            "depth_write_mask = zero\r\n" +
            "if $ttl_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $ttl_count > 0\r\n" +
            "    drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "endif\r\n" +
            "\r\n" +
            "[CustomShaderTTLCaptureColor]\r\n" +
            "scope = caller\r\n" +
            "depth_write_mask = zero\r\n" +
            "blend[0] = disable\r\n" +
            "write_mask[0] = all\r\n" +
            "o0 = Resource\\PB\\TTLColor\r\n" +
            "o1 = null\r\n" +
            "o2 = null\r\n" +
            "o3 = null\r\n" +
            "o4 = null\r\n" +
            "o5 = null\r\n" +
            "o6 = null\r\n" +
            "o7 = null\r\n" +
            "clear = Resource\\PB\\TTLColor 0 0 0 0\r\n" +
            "if $ttl_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $ttl_count > 0\r\n" +
            "    drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "endif\r\n" +
            "o0 = default\r\n" +
            "o1 = default\r\n" +
            "o2 = default\r\n" +
            "o3 = default\r\n" +
            "o4 = default\r\n" +
            "o5 = default\r\n" +
            "o6 = default\r\n" +
            "o7 = default\r\n" +
            "\r\n" +
            "[CustomShaderTTLCaptureMask0]\r\n" +
            "scope = caller\r\n" +
            "ps = shaders\\pb_ttl_mask_r.hlsl\r\n" +
            "depth_write_mask = zero\r\n" +
            "blend[0] = disable\r\n" +
            "write_mask[0] = all\r\n" +
            "o0 = Resource\\PB\\TTLMask\r\n" +
            "o1 = null\r\n" +
            "o2 = null\r\n" +
            "o3 = null\r\n" +
            "o4 = null\r\n" +
            "o5 = null\r\n" +
            "o6 = null\r\n" +
            "o7 = null\r\n" +
            "clear = Resource\\PB\\TTLMask 0 0 0 0\r\n" +
            "if $ttl_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $ttl_count > 0\r\n" +
            "    drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "endif\r\n" +
            "o0 = default\r\n" +
            "o1 = default\r\n" +
            "o2 = default\r\n" +
            "o3 = default\r\n" +
            "o4 = default\r\n" +
            "o5 = default\r\n" +
            "o6 = default\r\n" +
            "o7 = default\r\n" +
            "\r\n" +
            "[CustomShaderTTLCaptureMask1]\r\n" +
            "scope = caller\r\n" +
            "ps = shaders\\pb_ttl_mask_g.hlsl\r\n" +
            "depth_write_mask = zero\r\n" +
            "blend[0] = disable\r\n" +
            "write_mask[0] = all\r\n" +
            "o0 = Resource\\PB\\TTLMask\r\n" +
            "o1 = null\r\n" +
            "o2 = null\r\n" +
            "o3 = null\r\n" +
            "o4 = null\r\n" +
            "o5 = null\r\n" +
            "o6 = null\r\n" +
            "o7 = null\r\n" +
            "clear = Resource\\PB\\TTLMask 0 0 0 0\r\n" +
            "if $ttl_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $ttl_count > 0\r\n" +
            "    drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "endif\r\n" +
            "o0 = default\r\n" +
            "o1 = default\r\n" +
            "o2 = default\r\n" +
            "o3 = default\r\n" +
            "o4 = default\r\n" +
            "o5 = default\r\n" +
            "o6 = default\r\n" +
            "o7 = default\r\n" +
            "\r\n" +
            "[CustomShaderTTLCaptureMask2]\r\n" +
            "scope = caller\r\n" +
            "ps = shaders\\pb_ttl_mask_b.hlsl\r\n" +
            "depth_write_mask = zero\r\n" +
            "blend[0] = disable\r\n" +
            "write_mask[0] = all\r\n" +
            "o0 = Resource\\PB\\TTLMask\r\n" +
            "o1 = null\r\n" +
            "o2 = null\r\n" +
            "o3 = null\r\n" +
            "o4 = null\r\n" +
            "o5 = null\r\n" +
            "o6 = null\r\n" +
            "o7 = null\r\n" +
            "clear = Resource\\PB\\TTLMask 0 0 0 0\r\n" +
            "if $ttl_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $ttl_count > 0\r\n" +
            "    drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "endif\r\n" +
            "o0 = default\r\n" +
            "o1 = default\r\n" +
            "o2 = default\r\n" +
            "o3 = default\r\n" +
            "o4 = default\r\n" +
            "o5 = default\r\n" +
            "o6 = default\r\n" +
            "o7 = default\r\n" +
            "\r\n" +
            "[CustomShaderTTLCaptureMask3]\r\n" +
            "scope = caller\r\n" +
            "ps = shaders\\pb_ttl_mask_a.hlsl\r\n" +
            "depth_write_mask = zero\r\n" +
            "blend[0] = disable\r\n" +
            "write_mask[0] = all\r\n" +
            "o0 = Resource\\PB\\TTLMask\r\n" +
            "o1 = null\r\n" +
            "o2 = null\r\n" +
            "o3 = null\r\n" +
            "o4 = null\r\n" +
            "o5 = null\r\n" +
            "o6 = null\r\n" +
            "o7 = null\r\n" +
            "clear = Resource\\PB\\TTLMask 0 0 0 0\r\n" +
            "if $ttl_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $ttl_count > 0\r\n" +
            "    drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "endif\r\n" +
            "o0 = default\r\n" +
            "o1 = default\r\n" +
            "o2 = default\r\n" +
            "o3 = default\r\n" +
            "o4 = default\r\n" +
            "o5 = default\r\n" +
            "o6 = default\r\n" +
            "o7 = default\r\n" +
            "\r\n" +
            "[CustomShaderTTLComposite]\r\n" +
            "scope = inline\r\n" +
            "vs = shaders\\pb_ttl_composite_vs.hlsl\r\n" +
            "ps = shaders\\pb_ttl_composite_ps.hlsl\r\n" +
            "blend[0] = add src_alpha inv_src_alpha\r\n" +
            "alpha[0] = add zero one\r\n" +
            "write_mask[1] = 0\r\n" +
            "write_mask[2] = 0\r\n" +
            "write_mask[3] = 0\r\n" +
            "write_mask[4] = 0\r\n" +
            "write_mask[5] = 0\r\n" +
            "write_mask[6] = 0\r\n" +
            "write_mask[7] = 0\r\n" +
            "depth_enable = false\r\n" +
            "depth_write_mask = zero\r\n" +
            "stencil_enable = false\r\n" +
            "cull = none\r\n" +
            "topology = triangle_list\r\n" +
            "root_const[0] = $ttl_alpha\r\n" +
            "root_const[1] = $ttl_mask_invert\r\n" +
            "root_const[2] = $ttl_v\r\n" +
            "root_const[3] = $ttl_threshold\r\n" +
            "ps-t0 = ref Resource\\PB\\TTLColor\r\n" +
            "ps-t1 = ref Resource\\PB\\TTLMask\r\n" +
            "draw = 3, 0\r\n" +
            "\r\n" +
            "[CustomShaderTTLDepthSolid]\r\n" +
            "scope = caller\r\n" +
            "ps = shaders\\pb_ttl_depth_solid.hlsl\r\n" +
            "depth_write_mask = all\r\n" +
            "blend[0] = disable\r\n" +
            "write_mask[0] = 0\r\n" +
            "write_mask[1] = 0\r\n" +
            "write_mask[2] = 0\r\n" +
            "write_mask[3] = 0\r\n" +
            "write_mask[4] = 0\r\n" +
            "write_mask[5] = 0\r\n" +
            "write_mask[6] = 0\r\n" +
            "write_mask[7] = 0\r\n" +
            "if $ttl_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $ttl_count > 0\r\n" +
            "    drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "endif\r\n" +
            "\r\n" +
            "[CustomShaderTTLCutoutColor]\r\n" +
            "scope = caller\r\n" +
            "depth_func = equal\r\n" +
            "depth_write_mask = zero\r\n" +
            "if $ttl_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $ttl_count > 0\r\n" +
            "    drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "endif\r\n" +
            "\r\n" +
            "[CustomShaderTTLDepthMid]\r\n" +
            "scope = caller\r\n" +
            "defer = end_render_pass\r\n" +
            "ps = shaders\\pb_ttl_depth_mid.hlsl\r\n" +
            "depth_write_mask = zero\r\n" +
            "stencil_enable = true\r\n" +
            "stencil_read_mask = 0x40\r\n" +
            "stencil_write_mask = 0x40\r\n" +
            "stencil_ref = 64\r\n" +
            "stencil_front = always replace keep keep\r\n" +
            "stencil_back = always replace keep keep\r\n" +
            "blend[0] = disable\r\n" +
            "write_mask[0] = 0\r\n" +
            "write_mask[1] = 0\r\n" +
            "write_mask[2] = 0\r\n" +
            "write_mask[3] = 0\r\n" +
            "write_mask[4] = 0\r\n" +
            "write_mask[5] = 0\r\n" +
            "write_mask[6] = 0\r\n" +
            "write_mask[7] = 0\r\n" +
            "if $ttl_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $ttl_count > 0\r\n" +
            "    drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "endif\r\n" +
            "\r\n" +
            "[CustomShaderTTLBlendMid]\r\n" +
            "scope = caller\r\n" +
            "defer = end_render_pass\r\n" +
            "depth_write_mask = zero\r\n" +
            "stencil_enable = true\r\n" +
            "stencil_read_mask = 0x40\r\n" +
            "stencil_write_mask = 0x40\r\n" +
            "stencil_ref = 64\r\n" +
            "stencil_front = equal zero keep keep\r\n" +
            "stencil_back = equal zero keep keep\r\n" +
            "blend[0] = add blend_factor inv_blend_factor\r\n" +
            "alpha[0] = add zero one\r\n" +
            "write_mask[1] = 0\r\n" +
            "write_mask[2] = 0\r\n" +
            "write_mask[3] = 0\r\n" +
            "blend_factor[0] = $ttl_mid_alpha\r\n" +
            "blend_factor[1] = $ttl_mid_alpha\r\n" +
            "blend_factor[2] = $ttl_mid_alpha\r\n" +
            "blend_factor[3] = $ttl_mid_alpha\r\n" +
            "if $ttl_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $ttl_count > 0\r\n" +
            "    drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "endif\r\n" +
            "\r\n" +
            "[CustomShaderTTLDepthLight]\r\n" +
            "scope = caller\r\n" +
            "defer = end_render_pass\r\n" +
            "ps = shaders\\pb_ttl_depth_light.hlsl\r\n" +
            "depth_write_mask = zero\r\n" +
            "stencil_enable = true\r\n" +
            "stencil_read_mask = 0x40\r\n" +
            "stencil_write_mask = 0x40\r\n" +
            "stencil_ref = 64\r\n" +
            "stencil_front = always replace keep keep\r\n" +
            "stencil_back = always replace keep keep\r\n" +
            "blend[0] = disable\r\n" +
            "write_mask[0] = 0\r\n" +
            "write_mask[1] = 0\r\n" +
            "write_mask[2] = 0\r\n" +
            "write_mask[3] = 0\r\n" +
            "write_mask[4] = 0\r\n" +
            "write_mask[5] = 0\r\n" +
            "write_mask[6] = 0\r\n" +
            "write_mask[7] = 0\r\n" +
            "if $ttl_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $ttl_count > 0\r\n" +
            "    drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "endif\r\n" +
            "\r\n" +
            "[CustomShaderTTLBlendLight]\r\n" +
            "scope = caller\r\n" +
            "defer = end_render_pass\r\n" +
            "depth_write_mask = zero\r\n" +
            "stencil_enable = true\r\n" +
            "stencil_read_mask = 0x40\r\n" +
            "stencil_write_mask = 0x40\r\n" +
            "stencil_ref = 64\r\n" +
            "stencil_front = equal zero keep keep\r\n" +
            "stencil_back = equal zero keep keep\r\n" +
            "blend[0] = add blend_factor inv_blend_factor\r\n" +
            "alpha[0] = add zero one\r\n" +
            "write_mask[1] = 0\r\n" +
            "write_mask[2] = 0\r\n" +
            "write_mask[3] = 0\r\n" +
            "blend_factor[0] = $ttl_light_alpha\r\n" +
            "blend_factor[1] = $ttl_light_alpha\r\n" +
            "blend_factor[2] = $ttl_light_alpha\r\n" +
            "blend_factor[3] = $ttl_light_alpha\r\n" +
            "if $ttl_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $ttl_count > 0\r\n" +
            "    drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "endif\r\n" +
            "\r\n" +
            extraTtlShaderSections +
            "[CommandListTTLDraw]\r\n" +
            "if $pb_is_outline_pass == 0 && $ttl_enabled != 0\r\n" +
            "  if ps != 2\r\n" +
            "    if $ttl_has_mask == 1 && Resource\\PB\\TTLMaskTex->width > 0\r\n" +
            "        if $pb_is_color_pass == 1\r\n" +
            "          if o0->width > 0 && o0->height > 0 && (o0->format == 10 || o0->format == 26 || o0->format == 28 || o0->format == 29 || o0->format == 24)\r\n" +
            "            if $ttl_split_sheer == 1\r\n" +
            "                if Resource\\PB\\CurrentDiffuse->width == 0\r\n" +
            "                    Resource\\PB\\TTLSavedT3 = ref ps-t3\r\n" +
            "                endif\r\n" +
            "                if $ttl_has_cutout == 1 && Resource\\PB\\TTLCutoutTex->width > 0\r\n" +
            "                    ps-t3 = ref Resource\\PB\\TTLCutoutTex\r\n" +
            "                    run = CustomShader\\PB\\TTLSplitCutoutStencil\r\n" +
            "                    ps-t3 = ref Resource\\PB\\TTLMaskTex\r\n" +
            BuildChannelDispatchIfChain("                    ", "TTLSplitSolidDepthMasked", "TTLSplitSolidDepthMasked3") +
            "                    run = CustomShader\\PB\\TTLSplitClearStencil\r\n" +
            "                else\r\n" +
            "                    ps-t3 = ref Resource\\PB\\TTLMaskTex\r\n" +
            BuildChannelDispatchIfChain("                    ", "TTLSplitSolidDepth", "TTLSplitSolidDepth3") +
            "                endif\r\n" +
            BuildRestoreT3Lines("                ") +
            "                run = CustomShader\\PB\\TTLCutoutColor\r\n" +
            "                if $ttl_alpha > 0.005\r\n" +
            "                    if $ttl_has_cutout == 1 && Resource\\PB\\TTLCutoutTex->width > 0\r\n" +
            "                        ps-t3 = ref Resource\\PB\\TTLCutoutTex\r\n" +
            "                        run = CustomShader\\PB\\TTLSplitCutoutDeferred\r\n" +
            "                        ps-t3 = ref Resource\\PB\\TTLMaskTex\r\n" +
            BuildChannelDispatchIfChain("                        ", "TTLSplitClearSolidDeferred", "TTLSplitClearSolidDeferred3") +
            "                    else\r\n" +
            "                        ps-t3 = ref Resource\\PB\\TTLMaskTex\r\n" +
            BuildChannelDispatchIfChain("                        ", "TTLSplitSheerDeferred", "TTLSplitSheerDeferred3") +
            "                    endif\r\n" +
            BuildRestoreT3Lines("                    ") +
            "                    run = CustomShader\\PB\\TTLBlendSheer\r\n" +
            "                endif\r\n" +
            "            elif $ttl_mask_invert == 1\r\n" +
            "                $ttl_mid_alpha = 0.65 * $ttl_alpha\r\n" +
            "                $ttl_light_alpha = 0.30 * $ttl_alpha\r\n" +
            "                if Resource\\PB\\CurrentDiffuse->width == 0\r\n" +
            "                    Resource\\PB\\TTLSavedT3 = ref ps-t3\r\n" +
            "                endif\r\n" +
            "                ps-t3 = ref Resource\\PB\\TTLMaskTex\r\n" +
            BuildChannelDispatchIfChain("                ", "TTLDepthSolid", "TTLDepthSolid") +
            BuildRestoreT3Lines("                ") +
            "                run = CustomShader\\PB\\TTLCutoutColor\r\n" +
            "                ps-t3 = ref Resource\\PB\\TTLMaskTex\r\n" +
            BuildChannelDispatchIfChain("                ", "TTLDepthMid", "TTLDepthMid") +
            BuildRestoreT3Lines("                ") +
            "                run = CustomShader\\PB\\TTLBlendMid\r\n" +
            "                ps-t3 = ref Resource\\PB\\TTLMaskTex\r\n" +
            BuildChannelDispatchIfChain("                ", "TTLDepthLight", "TTLDepthLight") +
            BuildRestoreT3Lines("                ") +
            "                run = CustomShader\\PB\\TTLBlendLight\r\n" +
            "            elif o0->format == 10 || o0->format == 26\r\n" +
            "                if Resource\\PB\\TTLColor->width != o0->width || Resource\\PB\\TTLColor->height != o0->height || Resource\\PB\\TTLColor->format != o0->format\r\n" +
            "                    Resource\\PB\\TTLColor = copy_desc o0\r\n" +
            "                endif\r\n" +
            "                if Resource\\PB\\TTLMask->width != o0->width || Resource\\PB\\TTLMask->height != o0->height\r\n" +
            "                    Resource\\PB\\TTLMask = copy_desc o0\r\n" +
            "                endif\r\n" +
            "                if Resource\\PB\\TTLColor->width > 0 && Resource\\PB\\TTLMask->width > 0\r\n" +
            "                    run = CustomShader\\PB\\TTLCaptureColor\r\n" +
            "                    if Resource\\PB\\CurrentDiffuse->width == 0\r\n" +
            "                        Resource\\PB\\TTLSavedT3 = ref ps-t3\r\n" +
            "                    endif\r\n" +
            "                    ps-t3 = ref Resource\\PB\\TTLMaskTex\r\n" +
            "                    if $ttl_mask_channel == 0\r\n" +
            "                        run = CustomShader\\PB\\TTLCaptureMask0\r\n" +
            "                    elif $ttl_mask_channel == 1\r\n" +
            "                        run = CustomShader\\PB\\TTLCaptureMask1\r\n" +
            "                    elif $ttl_mask_channel == 2\r\n" +
            "                        run = CustomShader\\PB\\TTLCaptureMask2\r\n" +
            "                    else\r\n" +
            "                        run = CustomShader\\PB\\TTLCaptureMask3\r\n" +
            "                    endif\r\n" +
            BuildRestoreT3Lines("                    ") +
            "                    run = CustomShader\\PB\\TTLComposite\r\n" +
            "                else\r\n" +
            "                    $ttl_alpha = 0.45\r\n" +
            "                    run = CustomShader\\PB\\TTLBlend\r\n" +
            "                endif\r\n" +
            "            else\r\n" +
            "                $ttl_alpha = 0.45\r\n" +
            "                run = CustomShader\\PB\\TTLBlend\r\n" +
            "            endif\r\n" +
            "          elif $ttl_split_sheer == 0 && o0->width > 0\r\n" +
            "            if $ttl_auto == 1\r\n" +
            "                drawindexed = auto\r\n" +
            "            elif $ttl_count > 0\r\n" +
            "                drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "            endif\r\n" +
            "          endif\r\n" +
            "        elif $ttl_split_sheer == 0 && o0->width > 0\r\n" +
            "            if $ttl_auto == 1\r\n" +
            "                drawindexed = auto\r\n" +
            "            elif $ttl_count > 0\r\n" +
            "                drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "            endif\r\n" +
            "        endif\r\n" +
            "    elif $ttl_alpha >= 0.995\r\n" +
            "        if $ttl_auto == 1\r\n" +
            "            drawindexed = auto\r\n" +
            "        elif $ttl_count > 0\r\n" +
            "            drawindexed = $ttl_count, $ttl_start, $ttl_base\r\n" +
            "        endif\r\n" +
            "    elif $ttl_alpha > 0.005\r\n" +
            "        run = CustomShader\\PB\\TTLBlend\r\n" +
            "    endif\r\n" +
            "  endif\r\n" +
            "endif\r\n" +
            "$ttl_enabled = 1\r\n" +
            "$ttl_alpha = 0.5\r\n" +
            "$ttl_count = 0\r\n" +
            "$ttl_start = 0\r\n" +
            "$ttl_base = 0\r\n" +
            "$ttl_auto = 0\r\n" +
            "$ttl_has_mask = 0\r\n" +
            "$ttl_has_cutout = 0\r\n" +
            "$ttl_split_sheer = 0\r\n" +
            "$ttl_mask_channel = 0\r\n" +
            "$ttl_mask_invert = 0\r\n" +
            "$ttl_v = 1.0\r\n" +
            "$ttl_threshold = 0.999\r\n" +
            "Resource\\PB\\TTLMaskTex = null\r\n" +
            "Resource\\PB\\TTLCutoutTex = null\r\n" +
            "\r\n" +
            "[CustomShaderRFXCutoutDepth]\r\n" +
            "scope = caller\r\n" +
            "ps = shaders\\pb_rfx_cutout_depth.hlsl\r\n" +
            "depth_write_mask = all\r\n" +
            "blend[0] = disable\r\n" +
            "write_mask[0] = 0\r\n" +
            "write_mask[1] = 0\r\n" +
            "write_mask[2] = 0\r\n" +
            "write_mask[3] = 0\r\n" +
            "write_mask[4] = 0\r\n" +
            "write_mask[5] = 0\r\n" +
            "write_mask[6] = 0\r\n" +
            "write_mask[7] = 0\r\n" +
            "if $rfx_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $rfx_count > 0\r\n" +
            "    drawindexed = $rfx_count, $rfx_start, $rfx_base\r\n" +
            "endif\r\n" +
            "\r\n" +
            "[CustomShaderRFXCutoutColor]\r\n" +
            "scope = caller\r\n" +
            "depth_func = equal\r\n" +
            "depth_write_mask = zero\r\n" +
            "if $rfx_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $rfx_count > 0\r\n" +
            "    drawindexed = $rfx_count, $rfx_start, $rfx_base\r\n" +
            "endif\r\n" +
            "\r\n" +
            "[CustomShaderRFXCaptureColor]\r\n" +
            "scope = caller\r\n" +
            "depth_write_mask = zero\r\n" +
            "blend[0] = disable\r\n" +
            "write_mask[0] = all\r\n" +
            "o0 = Resource\\PB\\TTLColor\r\n" +
            "o1 = null\r\n" +
            "o2 = null\r\n" +
            "o3 = null\r\n" +
            "o4 = null\r\n" +
            "o5 = null\r\n" +
            "o6 = null\r\n" +
            "o7 = null\r\n" +
            "clear = Resource\\PB\\TTLColor 0 0 0 0\r\n" +
            "if $rfx_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $rfx_count > 0\r\n" +
            "    drawindexed = $rfx_count, $rfx_start, $rfx_base\r\n" +
            "endif\r\n" +
            "o0 = default\r\n" +
            "o1 = default\r\n" +
            "o2 = default\r\n" +
            "o3 = default\r\n" +
            "o4 = default\r\n" +
            "o5 = default\r\n" +
            "o6 = default\r\n" +
            "o7 = default\r\n" +
            "\r\n" +
            "[CustomShaderRFXCaptureMask]\r\n" +
            "scope = caller\r\n" +
            "ps = shaders\\pb_ttl_mask_a.hlsl\r\n" +
            "depth_write_mask = zero\r\n" +
            "blend[0] = disable\r\n" +
            "write_mask[0] = all\r\n" +
            "o0 = Resource\\PB\\TTLMask\r\n" +
            "o1 = null\r\n" +
            "o2 = null\r\n" +
            "o3 = null\r\n" +
            "o4 = null\r\n" +
            "o5 = null\r\n" +
            "o6 = null\r\n" +
            "o7 = null\r\n" +
            "clear = Resource\\PB\\TTLMask 0 0 0 0\r\n" +
            "if $rfx_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $rfx_count > 0\r\n" +
            "    drawindexed = $rfx_count, $rfx_start, $rfx_base\r\n" +
            "endif\r\n" +
            "o0 = default\r\n" +
            "o1 = default\r\n" +
            "o2 = default\r\n" +
            "o3 = default\r\n" +
            "o4 = default\r\n" +
            "o5 = default\r\n" +
            "o6 = default\r\n" +
            "o7 = default\r\n" +
            "\r\n" +
            "[CustomShaderRFXComposite]\r\n" +
            "scope = inline\r\n" +
            "vs = shaders\\pb_ttl_composite_vs.hlsl\r\n" +
            "ps = shaders\\pb_ttl_composite_ps.hlsl\r\n" +
            "blend[0] = add src_alpha inv_src_alpha\r\n" +
            "alpha[0] = add zero one\r\n" +
            "write_mask[1] = 0\r\n" +
            "write_mask[2] = 0\r\n" +
            "write_mask[3] = 0\r\n" +
            "write_mask[4] = 0\r\n" +
            "write_mask[5] = 0\r\n" +
            "write_mask[6] = 0\r\n" +
            "write_mask[7] = 0\r\n" +
            "depth_enable = false\r\n" +
            "depth_write_mask = zero\r\n" +
            "stencil_enable = false\r\n" +
            "cull = none\r\n" +
            "topology = triangle_list\r\n" +
            "root_const[0] = 1.0\r\n" +
            "root_const[1] = 1.0\r\n" +
            "root_const[2] = 1.0\r\n" +
            "root_const[3] = 0.995\r\n" +
            "ps-t0 = ref Resource\\PB\\TTLColor\r\n" +
            "ps-t1 = ref Resource\\PB\\TTLMask\r\n" +
            "draw = 3, 0\r\n" +
            "\r\n" +
            "[CustomShaderRFXCaptureGlowFirst]\r\n" +
            "scope = caller\r\n" +
            "ps = shaders\\pb_rfx_glow_capture.hlsl\r\n" +
            "depth_write_mask = zero\r\n" +
            "blend[0] = disable\r\n" +
            "write_mask[0] = all\r\n" +
            "o0 = Resource\\PB\\RFXGlow\r\n" +
            "o1 = null\r\n" +
            "o2 = null\r\n" +
            "o3 = null\r\n" +
            "o4 = null\r\n" +
            "o5 = null\r\n" +
            "o6 = null\r\n" +
            "o7 = null\r\n" +
            "clear = Resource\\PB\\RFXGlow 0 0 0 0\r\n" +
            "if $rfx_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $rfx_count > 0\r\n" +
            "    drawindexed = $rfx_count, $rfx_start, $rfx_base\r\n" +
            "endif\r\n" +
            "o0 = default\r\n" +
            "o1 = default\r\n" +
            "o2 = default\r\n" +
            "o3 = default\r\n" +
            "o4 = default\r\n" +
            "o5 = default\r\n" +
            "o6 = default\r\n" +
            "o7 = default\r\n" +
            "\r\n" +
            "[CustomShaderRFXCaptureGlow]\r\n" +
            "scope = caller\r\n" +
            "ps = shaders\\pb_rfx_glow_capture.hlsl\r\n" +
            "depth_write_mask = zero\r\n" +
            "blend[0] = disable\r\n" +
            "write_mask[0] = all\r\n" +
            "o0 = Resource\\PB\\RFXGlow\r\n" +
            "o1 = null\r\n" +
            "o2 = null\r\n" +
            "o3 = null\r\n" +
            "o4 = null\r\n" +
            "o5 = null\r\n" +
            "o6 = null\r\n" +
            "o7 = null\r\n" +
            "if $rfx_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $rfx_count > 0\r\n" +
            "    drawindexed = $rfx_count, $rfx_start, $rfx_base\r\n" +
            "endif\r\n" +
            "o0 = default\r\n" +
            "o1 = default\r\n" +
            "o2 = default\r\n" +
            "o3 = default\r\n" +
            "o4 = default\r\n" +
            "o5 = default\r\n" +
            "o6 = default\r\n" +
            "o7 = default\r\n" +
            "\r\n" +
            "[CustomShaderRFXGlowComposite]\r\n" +
            "scope = inline\r\n" +
            "vs = shaders\\pb_ttl_composite_vs.hlsl\r\n" +
            "ps = shaders\\pb_rfx_glow_composite_ps.hlsl\r\n" +
            "blend[0] = add one inv_src_alpha\r\n" +
            "alpha[0] = add zero one\r\n" +
            "write_mask[1] = 0\r\n" +
            "write_mask[2] = 0\r\n" +
            "write_mask[3] = 0\r\n" +
            "write_mask[4] = 0\r\n" +
            "write_mask[5] = 0\r\n" +
            "write_mask[6] = 0\r\n" +
            "write_mask[7] = 0\r\n" +
            "depth_enable = false\r\n" +
            "depth_write_mask = zero\r\n" +
            "stencil_enable = false\r\n" +
            "cull = none\r\n" +
            "topology = triangle_list\r\n" +
            "root_const[0] = $rfx_eff_brightness\r\n" +
            "root_const[1] = $rfx_interpolate\r\n" +
            "root_const[2] = $rfx_h\r\n" +
            "root_const[3] = $rfx_s\r\n" +
            "ps-t0 = ref Resource\\PB\\RFXGlow\r\n" +
            "draw = 3, 0\r\n" +
            "\r\n" +
            "[CommandListRFXReset]\r\n" +
            "if $rfx_glow_dirty == 1\r\n" +
            "    run = CustomShader\\PB\\RFXGlowComposite\r\n" +
            "    $rfx_glow_dirty = 0\r\n" +
            "endif\r\n" +
            "$rfx_pending_has_fx = 0\r\n" +
            "$rfx_pending_has_glow = 0\r\n" +
            "$rfx_pending_brightness = 1.0\r\n" +
            "$rfx_pending_interpolate = 0.0\r\n" +
            "$rfx_pending_h = 0.0\r\n" +
            "$rfx_pending_s = 0.0\r\n" +
            "$rfx_pending_v = 0.0\r\n" +
            "$rfx_active = 0\r\n" +
            "$rfx_drawn_since_run = 0\r\n" +
            "$rfx_draw_mode = -1\r\n" +
            "$rfx_has_fx = 0\r\n" +
            "$rfx_has_glow = 0\r\n" +
            "$rfx_eff_brightness = 1.0\r\n" +
            "$rfx_interpolate = 0.0\r\n" +
            "$rfx_h = 0.0\r\n" +
            "$rfx_s = 0.0\r\n" +
            "$rfx_count = 0\r\n" +
            "$rfx_start = 0\r\n" +
            "$rfx_base = 0\r\n" +
            "$rfx_auto = 0\r\n" +
            "$rfx_cutout_ready = 0\r\n" +
            "Resource\\PB\\RFXPendingMask = null\r\n" +
            "Resource\\PB\\RFXPendingGlow = null\r\n" +
            "Resource\\PB\\RFXMaskTex = null\r\n" +
            "Resource\\PB\\RFXGlowTex = null\r\n" +
            "Resource\\PB\\CurrentDiffuse = null\r\n" +
            "\r\n" +
            "[CommandListRFXRun]\r\n" +
            "Resource\\PB\\RFXMaskTex = ref Resource\\PB\\RFXPendingMask\r\n" +
            "Resource\\PB\\RFXGlowTex = ref Resource\\PB\\RFXPendingGlow\r\n" +
            "$rfx_has_fx = $rfx_pending_has_fx\r\n" +
            "$rfx_has_glow = $rfx_pending_has_glow\r\n" +
            "$rfx_eff_brightness = $rfx_pending_brightness * (1.0 + $rfx_pending_v * 0.01)\r\n" +
            "if $rfx_eff_brightness < 0.0\r\n" +
            "    $rfx_eff_brightness = 0.0\r\n" +
            "endif\r\n" +
            "$rfx_interpolate = $rfx_pending_interpolate\r\n" +
            "$rfx_h = $rfx_pending_h\r\n" +
            "$rfx_s = $rfx_pending_s\r\n" +
            "if $rfx_has_fx == 1 || $rfx_has_glow == 1\r\n" +
            "    $rfx_active = 1\r\n" +
            "else\r\n" +
            "    $rfx_active = 0\r\n" +
            "endif\r\n" +
            "$rfx_drawn_since_run = 0\r\n" +
            "$rfx_draw_mode = -1\r\n" +
            "$rfx_pending_has_fx = 0\r\n" +
            "$rfx_pending_has_glow = 0\r\n" +
            "$rfx_pending_brightness = 1.0\r\n" +
            "$rfx_pending_interpolate = 0.0\r\n" +
            "$rfx_pending_h = 0.0\r\n" +
            "$rfx_pending_s = 0.0\r\n" +
            "$rfx_pending_v = 0.0\r\n" +
            "Resource\\PB\\RFXPendingMask = null\r\n" +
            "Resource\\PB\\RFXPendingGlow = null\r\n" +
            "\r\n" +
            "[CommandListRFXDraw]\r\n" +
            "if $rfx_active == 0\r\n" +
            "    if $rfx_auto == 1\r\n" +
            "        drawindexed = auto\r\n" +
            "    elif $rfx_count > 0\r\n" +
            "        drawindexed = $rfx_count, $rfx_start, $rfx_base\r\n" +
            "    endif\r\n" +
            "else\r\n" +
            "    if $rfx_draw_mode < 0\r\n" +
            "        $rfx_drawn_since_run = 1\r\n" +
            "        $rfx_draw_mode = 0\r\n" +
            "        if $pb_is_outline_pass == 0\r\n" +
            "          if ps != 2\r\n" +
            "            if $rfx_has_fx == 1 && Resource\\PB\\RFXMaskTex->width > 0\r\n" +
            "                if $pb_is_color_pass == 1\r\n" +
            "                    if o0->width > 0 && o0->height > 0 && (o0->format == 10 || o0->format == 26)\r\n" +
            "                        if Resource\\PB\\CurrentDiffuse->width > 0\r\n" +
            "                            $rfx_draw_mode = 1\r\n" +
            "                        else\r\n" +
            "                            $rfx_draw_mode = 2\r\n" +
            "                        endif\r\n" +
            "                        if $rfx_has_glow == 1\r\n" +
            "                            if Resource\\PB\\RFXGlowTex->width > 0\r\n" +
            "                                if Resource\\PB\\RFXGlow->width != o0->width || Resource\\PB\\RFXGlow->height != o0->height\r\n" +
            "                                    Resource\\PB\\RFXGlow = copy_desc o0\r\n" +
            "                                endif\r\n" +
            "                                if Resource\\PB\\RFXGlow->width > 0\r\n" +
            "                                    if $rfx_draw_mode == 1\r\n" +
            "                                        $rfx_draw_mode = 3\r\n" +
            "                                    else\r\n" +
            "                                        $rfx_draw_mode = 4\r\n" +
            "                                    endif\r\n" +
            "                                endif\r\n" +
            "                            endif\r\n" +
            "                        endif\r\n" +
            "                    elif o0->width == 0\r\n" +
            "                        $rfx_draw_mode = 7\r\n" +
            "                    endif\r\n" +
            "                elif o0->width == 0\r\n" +
            "                    $rfx_draw_mode = 7\r\n" +
            "                endif\r\n" +
            "            elif $rfx_has_glow == 1 && $pb_is_color_pass == 1\r\n" +
            "                if ps != 4\r\n" +
            "                    if Resource\\PB\\RFXGlowTex->width > 0\r\n" +
            "                        if o0->width > 0 && o0->height > 0 && (o0->format == 10 || o0->format == 26)\r\n" +
            "                            if Resource\\PB\\RFXGlow->width != o0->width || Resource\\PB\\RFXGlow->height != o0->height\r\n" +
            "                                Resource\\PB\\RFXGlow = copy_desc o0\r\n" +
            "                            endif\r\n" +
            "                            if Resource\\PB\\RFXGlow->width > 0\r\n" +
            "                                if Resource\\PB\\CurrentDiffuse->width > 0\r\n" +
            "                                    $rfx_draw_mode = 5\r\n" +
            "                                else\r\n" +
            "                                    $rfx_draw_mode = 6\r\n" +
            "                                endif\r\n" +
            "                            endif\r\n" +
            "                        endif\r\n" +
            "                    endif\r\n" +
            "                endif\r\n" +
            "            endif\r\n" +
            "          endif\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "    if $rfx_draw_mode == 0\r\n" +
            "        if $rfx_auto == 1\r\n" +
            "            drawindexed = auto\r\n" +
            "        elif $rfx_count > 0\r\n" +
            "            drawindexed = $rfx_count, $rfx_start, $rfx_base\r\n" +
            "        endif\r\n" +
            "    elif $rfx_draw_mode == 3\r\n" +
            "        ps-t3 = ref Resource\\PB\\RFXMaskTex\r\n" +
            "        run = CustomShader\\PB\\RFXCutoutDepth\r\n" +
            "        ps-t3 = ref Resource\\PB\\CurrentDiffuse\r\n" +
            "        run = CustomShader\\PB\\RFXCutoutColor\r\n" +
            "        ps-t3 = ref Resource\\PB\\RFXGlowTex\r\n" +
            "        if $rfx_glow_dirty == 0\r\n" +
            "            run = CustomShader\\PB\\RFXCaptureGlowFirst\r\n" +
            "            $rfx_glow_dirty = 1\r\n" +
            "        else\r\n" +
            "            run = CustomShader\\PB\\RFXCaptureGlow\r\n" +
            "        endif\r\n" +
            "        ps-t3 = ref Resource\\PB\\CurrentDiffuse\r\n" +
            "    elif $rfx_draw_mode == 1\r\n" +
            "        ps-t3 = ref Resource\\PB\\RFXMaskTex\r\n" +
            "        run = CustomShader\\PB\\RFXCutoutDepth\r\n" +
            "        ps-t3 = ref Resource\\PB\\CurrentDiffuse\r\n" +
            "        run = CustomShader\\PB\\RFXCutoutColor\r\n" +
            "    elif $rfx_draw_mode == 4\r\n" +
            "        Resource\\PB\\RFXSavedT3 = ref ps-t3\r\n" +
            "        ps-t3 = ref Resource\\PB\\RFXMaskTex\r\n" +
            "        run = CustomShader\\PB\\RFXCutoutDepth\r\n" +
            "        ps-t3 = ref Resource\\PB\\RFXSavedT3\r\n" +
            "        run = CustomShader\\PB\\RFXCutoutColor\r\n" +
            "        ps-t3 = ref Resource\\PB\\RFXGlowTex\r\n" +
            "        if $rfx_glow_dirty == 0\r\n" +
            "            run = CustomShader\\PB\\RFXCaptureGlowFirst\r\n" +
            "            $rfx_glow_dirty = 1\r\n" +
            "        else\r\n" +
            "            run = CustomShader\\PB\\RFXCaptureGlow\r\n" +
            "        endif\r\n" +
            "        ps-t3 = ref Resource\\PB\\RFXSavedT3\r\n" +
            "    elif $rfx_draw_mode == 2\r\n" +
            "        Resource\\PB\\RFXSavedT3 = ref ps-t3\r\n" +
            "        ps-t3 = ref Resource\\PB\\RFXMaskTex\r\n" +
            "        run = CustomShader\\PB\\RFXCutoutDepth\r\n" +
            "        ps-t3 = ref Resource\\PB\\RFXSavedT3\r\n" +
            "        run = CustomShader\\PB\\RFXCutoutColor\r\n" +
            "    elif $rfx_draw_mode == 5\r\n" +
            "        if $rfx_auto == 1\r\n" +
            "            drawindexed = auto\r\n" +
            "        elif $rfx_count > 0\r\n" +
            "            drawindexed = $rfx_count, $rfx_start, $rfx_base\r\n" +
            "        endif\r\n" +
            "        ps-t3 = ref Resource\\PB\\RFXGlowTex\r\n" +
            "        if $rfx_glow_dirty == 0\r\n" +
            "            run = CustomShader\\PB\\RFXCaptureGlowFirst\r\n" +
            "            $rfx_glow_dirty = 1\r\n" +
            "        else\r\n" +
            "            run = CustomShader\\PB\\RFXCaptureGlow\r\n" +
            "        endif\r\n" +
            "        ps-t3 = ref Resource\\PB\\CurrentDiffuse\r\n" +
            "    elif $rfx_draw_mode == 6\r\n" +
            "        if $rfx_auto == 1\r\n" +
            "            drawindexed = auto\r\n" +
            "        elif $rfx_count > 0\r\n" +
            "            drawindexed = $rfx_count, $rfx_start, $rfx_base\r\n" +
            "        endif\r\n" +
            "        Resource\\PB\\RFXSavedT3 = ref ps-t3\r\n" +
            "        ps-t3 = ref Resource\\PB\\RFXGlowTex\r\n" +
            "        if $rfx_glow_dirty == 0\r\n" +
            "            run = CustomShader\\PB\\RFXCaptureGlowFirst\r\n" +
            "            $rfx_glow_dirty = 1\r\n" +
            "        else\r\n" +
            "            run = CustomShader\\PB\\RFXCaptureGlow\r\n" +
            "        endif\r\n" +
            "        ps-t3 = ref Resource\\PB\\RFXSavedT3\r\n" +
            "    endif\r\n" +
            "endif\r\n" +
            "if $kmc_active == 1\r\n" +
            "    $kmc_count = $rfx_count\r\n" +
            "    $kmc_start = $rfx_start\r\n" +
            "    $kmc_base = $rfx_base\r\n" +
            "    $kmc_auto = $rfx_auto\r\n" +
            "    run = CommandList\\PB\\KMCApply\r\n" +
            "    $kmc_count = 0\r\n" +
            "    $kmc_start = 0\r\n" +
            "    $kmc_base = 0\r\n" +
            "    $kmc_auto = 0\r\n" +
            "endif\r\n" +
            "$rfx_count = 0\r\n" +
            "$rfx_start = 0\r\n" +
            "$rfx_base = 0\r\n" +
            "$rfx_auto = 0\r\n" +
            "\r\n" +
            "[CommandListRFXCutoutPrepass]\r\n" +
            "$rfx_cutout_ready = 0\r\n" +
            "if $rfx_active == 1 && $rfx_has_fx == 1 && Resource\\PB\\RFXMaskTex->width > 0\r\n" +
            "    if $pb_is_outline_pass == 0 && ps != 2\r\n" +
            "        if $pb_is_color_pass == 1 && o0->width > 0 && o0->height > 0 && (o0->format == 10 || o0->format == 26)\r\n" +
            "            if Resource\\PB\\CurrentDiffuse->width > 0\r\n" +
            "                ps-t3 = ref Resource\\PB\\RFXMaskTex\r\n" +
            "                run = CustomShader\\PB\\RFXCutoutDepth\r\n" +
            "                ps-t3 = ref Resource\\PB\\CurrentDiffuse\r\n" +
            "            else\r\n" +
            "                Resource\\PB\\RFXSavedT3 = ref ps-t3\r\n" +
            "                ps-t3 = ref Resource\\PB\\RFXMaskTex\r\n" +
            "                run = CustomShader\\PB\\RFXCutoutDepth\r\n" +
            "                ps-t3 = ref Resource\\PB\\RFXSavedT3\r\n" +
            "            endif\r\n" +
            "            $rfx_cutout_ready = 1\r\n" +
            "        elif o0->width == 0\r\n" +
            "            Resource\\PB\\RFXSavedT3 = ref ps-t3\r\n" +
            "            ps-t3 = ref Resource\\PB\\RFXMaskTex\r\n" +
            "            run = CustomShader\\PB\\RFXCutoutDepth\r\n" +
            "            ps-t3 = ref Resource\\PB\\RFXSavedT3\r\n" +
            "            $rfx_cutout_ready = 2\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "endif\r\n" +
            "$rfx_count = 0\r\n" +
            "$rfx_start = 0\r\n" +
            "$rfx_base = 0\r\n" +
            "$rfx_auto = 0\r\n" +
            "\r\n" +
            "[CommandListRFXGlowPostpass]\r\n" +
            "if $rfx_active == 1 && $rfx_has_glow == 1 && Resource\\PB\\RFXGlowTex->width > 0\r\n" +
            "    if $pb_is_outline_pass == 0 && ps != 2 && $pb_is_color_pass == 1 && o0->width > 0 && o0->height > 0 && (o0->format == 10 || o0->format == 26)\r\n" +
            "        if Resource\\PB\\CurrentDiffuse->width > 0\r\n" +
            "            ps-t3 = ref Resource\\PB\\RFXGlowTex\r\n" +
            "            if $rfx_glow_dirty == 0\r\n" +
            "                run = CustomShader\\PB\\RFXCaptureGlowFirst\r\n" +
            "                $rfx_glow_dirty = 1\r\n" +
            "            else\r\n" +
            "                run = CustomShader\\PB\\RFXCaptureGlow\r\n" +
            "            endif\r\n" +
            "            ps-t3 = ref Resource\\PB\\CurrentDiffuse\r\n" +
            "        else\r\n" +
            "            Resource\\PB\\RFXSavedT3 = ref ps-t3\r\n" +
            "            ps-t3 = ref Resource\\PB\\RFXGlowTex\r\n" +
            "            if $rfx_glow_dirty == 0\r\n" +
            "                run = CustomShader\\PB\\RFXCaptureGlowFirst\r\n" +
            "                $rfx_glow_dirty = 1\r\n" +
            "            else\r\n" +
            "                run = CustomShader\\PB\\RFXCaptureGlow\r\n" +
            "            endif\r\n" +
            "            ps-t3 = ref Resource\\PB\\RFXSavedT3\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "endif\r\n" +
            "if $kmc_active == 1\r\n" +
            "    $kmc_count = $rfx_count\r\n" +
            "    $kmc_start = $rfx_start\r\n" +
            "    $kmc_base = $rfx_base\r\n" +
            "    $kmc_auto = $rfx_auto\r\n" +
            "    run = CommandList\\PB\\KMCApply\r\n" +
            "    $kmc_count = 0\r\n" +
            "    $kmc_start = 0\r\n" +
            "    $kmc_base = 0\r\n" +
            "    $kmc_auto = 0\r\n" +
            "endif\r\n" +
            "$rfx_count = 0\r\n" +
            "$rfx_start = 0\r\n" +
            "$rfx_base = 0\r\n" +
            "$rfx_auto = 0\r\n" +
            "\r\n" +
            "[CustomShaderKMCApply]\r\n" +
            "scope = caller\r\n" +
            "ps = shaders\\pb_kmc_apply.hlsl\r\n" +
            "depth_func = greater_equal\r\n" +
            "depth_write_mask = zero\r\n" +
            "blend[0] = add one inv_src_alpha\r\n" +
            "alpha[0] = add zero one\r\n" +
            "write_mask[0] = all\r\n" +
            "write_mask[1] = 0\r\n" +
            "write_mask[2] = 0\r\n" +
            "write_mask[3] = 0\r\n" +
            "write_mask[4] = 0\r\n" +
            "write_mask[5] = 0\r\n" +
            "write_mask[6] = 0\r\n" +
            "write_mask[7] = 0\r\n" +
            "if $kmc_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $kmc_count > 0\r\n" +
            "    drawindexed = $kmc_count, $kmc_start, $kmc_base\r\n" +
            "endif\r\n" +
            "\r\n" +
            "[CustomShaderKMCApplyScreen]\r\n" +
            "scope = caller\r\n" +
            "ps = shaders\\pb_kmc_apply.hlsl\r\n" +
            "depth_func = greater_equal\r\n" +
            "depth_write_mask = zero\r\n" +
            "blend[0] = add inv_dest_color one\r\n" +
            "alpha[0] = add zero one\r\n" +
            "write_mask[0] = all\r\n" +
            "write_mask[1] = 0\r\n" +
            "write_mask[2] = 0\r\n" +
            "write_mask[3] = 0\r\n" +
            "write_mask[4] = 0\r\n" +
            "write_mask[5] = 0\r\n" +
            "write_mask[6] = 0\r\n" +
            "write_mask[7] = 0\r\n" +
            "if $kmc_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $kmc_count > 0\r\n" +
            "    drawindexed = $kmc_count, $kmc_start, $kmc_base\r\n" +
            "endif\r\n" +
            "\r\n" +
            "[CustomShaderKMCApplyMul]\r\n" +
            "scope = caller\r\n" +
            "ps = shaders\\pb_kmc_apply.hlsl\r\n" +
            "depth_func = greater_equal\r\n" +
            "depth_write_mask = zero\r\n" +
            "blend[0] = add zero src_color\r\n" +
            "alpha[0] = add zero one\r\n" +
            "write_mask[0] = all\r\n" +
            "write_mask[1] = 0\r\n" +
            "write_mask[2] = 0\r\n" +
            "write_mask[3] = 0\r\n" +
            "write_mask[4] = 0\r\n" +
            "write_mask[5] = 0\r\n" +
            "write_mask[6] = 0\r\n" +
            "write_mask[7] = 0\r\n" +
            "if $kmc_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $kmc_count > 0\r\n" +
            "    drawindexed = $kmc_count, $kmc_start, $kmc_base\r\n" +
            "endif\r\n" +
            "\r\n" +
            "[CommandListKMCClear]\r\n" +
            "$kmc_blend1 = 1.0\r\n" +
            "$kmc_op1 = 0.0\r\n" +
            "$kmc_str1 = 1.0\r\n" +
            "$kmc_mask_op1 = 1.0\r\n" +
            "$kmc_blend2 = 1.0\r\n" +
            "$kmc_op2 = 0.0\r\n" +
            "$kmc_str2 = 1.0\r\n" +
            "$kmc_mask_op2 = 1.0\r\n" +
            "$kmc_blend3 = 1.0\r\n" +
            "$kmc_op3 = 0.0\r\n" +
            "$kmc_str3 = 1.0\r\n" +
            "$kmc_mask_op3 = 1.0\r\n" +
            "$kmc_active = 0\r\n" +
            "Resource\\PB\\KMCMc1 = null\r\n" +
            "Resource\\PB\\KMCMask1 = null\r\n" +
            "Resource\\PB\\KMCMc2 = null\r\n" +
            "Resource\\PB\\KMCMask2 = null\r\n" +
            "Resource\\PB\\KMCMc3 = null\r\n" +
            "Resource\\PB\\KMCMask3 = null\r\n" +
            "\r\n" +
            "[CommandListKMCSetParams]\r\n" +
            "$kmc_active = 0\r\n" +
            "if $kmc_op1 > 0.001 && Resource\\PB\\KMCMc1->width > 0\r\n" +
            "    $kmc_active = 1\r\n" +
            "elif $kmc_op2 > 0.001 && Resource\\PB\\KMCMc2->width > 0\r\n" +
            "    $kmc_active = 1\r\n" +
            "elif $kmc_op3 > 0.001 && Resource\\PB\\KMCMc3->width > 0\r\n" +
            "    $kmc_active = 1\r\n" +
            "endif\r\n" +
            "\r\n" +
            "[CommandListKMCApply]\r\n" +
            "if $kmc_active == 1 && $pb_is_color_pass == 1 && $pb_is_outline_pass == 0 && ps != 2 && o0->width > 0 && o0->height > 0 && (o0->format == 10 || o0->format == 26)\r\n" +
            "    Resource\\PB\\KMCSavedT3 = ref ps-t3\r\n" +
            "    Resource\\PB\\KMCSavedT5 = ref ps-t5\r\n" +
            "    if ps-t4->width > 0\r\n" +
            "        y501 = 1.0\r\n" +
            "    else\r\n" +
            "        y501 = 0.0\r\n" +
            "    endif\r\n" +
            "    z501 = 0.0\r\n" +
            "    w501 = 0.0\r\n" +
            "    if $kmc_op1 > 0.001 && Resource\\PB\\KMCMc1->width > 0\r\n" +
            "        ps-t3 = ref Resource\\PB\\KMCMc1\r\n" +
            "        if Resource\\PB\\KMCMask1->width > 0\r\n" +
            "            ps-t5 = ref Resource\\PB\\KMCMask1\r\n" +
            "            x501 = 1.0\r\n" +
            "        else\r\n" +
            "            x501 = 0.0\r\n" +
            "        endif\r\n" +
            "        x500 = $kmc_blend1\r\n" +
            "        y500 = $kmc_op1\r\n" +
            "        z500 = $kmc_str1\r\n" +
            "        w500 = $kmc_mask_op1\r\n" +
            "        if $kmc_blend1 >= 2.5\r\n" +
            "            run = CustomShader\\PB\\KMCApplyMul\r\n" +
            "        elif $kmc_blend1 >= 1.5\r\n" +
            "            run = CustomShader\\PB\\KMCApplyScreen\r\n" +
            "        else\r\n" +
            "            run = CustomShader\\PB\\KMCApply\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "    if $kmc_op2 > 0.001 && Resource\\PB\\KMCMc2->width > 0\r\n" +
            "        ps-t3 = ref Resource\\PB\\KMCMc2\r\n" +
            "        if Resource\\PB\\KMCMask2->width > 0\r\n" +
            "            ps-t5 = ref Resource\\PB\\KMCMask2\r\n" +
            "            x501 = 1.0\r\n" +
            "        else\r\n" +
            "            x501 = 0.0\r\n" +
            "        endif\r\n" +
            "        x500 = $kmc_blend2\r\n" +
            "        y500 = $kmc_op2\r\n" +
            "        z500 = $kmc_str2\r\n" +
            "        w500 = $kmc_mask_op2\r\n" +
            "        if $kmc_blend2 >= 2.5\r\n" +
            "            run = CustomShader\\PB\\KMCApplyMul\r\n" +
            "        elif $kmc_blend2 >= 1.5\r\n" +
            "            run = CustomShader\\PB\\KMCApplyScreen\r\n" +
            "        else\r\n" +
            "            run = CustomShader\\PB\\KMCApply\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "    if $kmc_op3 > 0.001 && Resource\\PB\\KMCMc3->width > 0\r\n" +
            "        ps-t3 = ref Resource\\PB\\KMCMc3\r\n" +
            "        if Resource\\PB\\KMCMask3->width > 0\r\n" +
            "            ps-t5 = ref Resource\\PB\\KMCMask3\r\n" +
            "            x501 = 1.0\r\n" +
            "        else\r\n" +
            "            x501 = 0.0\r\n" +
            "        endif\r\n" +
            "        x500 = $kmc_blend3\r\n" +
            "        y500 = $kmc_op3\r\n" +
            "        z500 = $kmc_str3\r\n" +
            "        w500 = $kmc_mask_op3\r\n" +
            "        if $kmc_blend3 >= 2.5\r\n" +
            "            run = CustomShader\\PB\\KMCApplyMul\r\n" +
            "        elif $kmc_blend3 >= 1.5\r\n" +
            "            run = CustomShader\\PB\\KMCApplyScreen\r\n" +
            "        else\r\n" +
            "            run = CustomShader\\PB\\KMCApply\r\n" +
            "        endif\r\n" +
            "    endif\r\n" +
            "    if Resource\\PB\\CurrentDiffuse->width > 0\r\n" +
            "        ps-t3 = ref Resource\\PB\\CurrentDiffuse\r\n" +
            "    else\r\n" +
            "        ps-t3 = ref Resource\\PB\\KMCSavedT3\r\n" +
            "    endif\r\n" +
            "    ps-t5 = ref Resource\\PB\\KMCSavedT5\r\n" +
            "    Resource\\PB\\KMCSavedT3 = null\r\n" +
            "    Resource\\PB\\KMCSavedT5 = null\r\n" +
            "    x500 = 0.0\r\n" +
            "    y500 = 0.0\r\n" +
            "    z500 = 0.0\r\n" +
            "    w500 = 0.0\r\n" +
            "    x501 = 0.0\r\n" +
            "    y501 = 0.0\r\n" +
            "endif\r\n" +
            "\r\n" +
            "[CommandListKMCDraw]\r\n" +
            "if $kmc_auto == 1\r\n" +
            "    drawindexed = auto\r\n" +
            "elif $kmc_count > 0\r\n" +
            "    drawindexed = $kmc_count, $kmc_start, $kmc_base\r\n" +
            "endif\r\n" +
            "if $kmc_active == 1\r\n" +
            "    run = CommandList\\PB\\KMCApply\r\n" +
            "endif\r\n" +
            "$kmc_count = 0\r\n" +
            "$kmc_start = 0\r\n" +
            "$kmc_base = 0\r\n" +
            "$kmc_auto = 0\r\n" +
            "\r\n" +
            "[CommandListKMCReset]\r\n" +
            "run = CommandList\\PB\\KMCClear\r\n";

        var coreIniPath = Path.Combine(coreDir, "pb_core.ini");
        var coreIniBytes = utf8NoBom.GetBytes(coreIniContent);
        if (dryRun)
        {
            return !IsSameFileBytes(coreIniPath, coreIniBytes) || auxPending;
        }

        var coreIniUpdated = WriteIfDifferent(coreIniPath, coreIniBytes);
        QuarantineF9ShaderDumpResidue(gameDirectory);
        return coreIniUpdated;
    }

    public static int CountF9ShaderDumpResidue(string gameDirectory) =>
        FindF9ShaderDumpStems(gameDirectory, out _).Count;

    /// <summary>
    /// Pressing F9 in-game exports raw unmodified &lt;hash&gt;-&lt;stage&gt;.bin + &lt;hash&gt;-&lt;stage&gt;.asm.txt pairs
    /// directly into ShaderFixes\. On subsequent F10 / game startup, 3DMigoto/Project Bunny indexes
    /// &lt;hash&gt;-&lt;stage&gt;.bin as an explicit manual ShaderFix (explicitStages != 0), silently suppressing
    /// all [ShaderRegex] rules (pb_core.ini IB arming, UI Sprite PS regex, Censor Remover, Hide UID)
    /// on those shaders. Quarantine paired (.bin + .asm.txt) dumps that have no authored .txt / _replace.txt fix.
    /// </summary>
    public static int QuarantineF9ShaderDumpResidue(string gameDirectory)
    {
        var stems = FindF9ShaderDumpStems(gameDirectory, out var shaderFixesDir);
        if (stems.Count == 0 || string.IsNullOrEmpty(shaderFixesDir))
        {
            return 0;
        }

        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var quarantineBase = Path.Combine(gameDirectory, StoreFolder, "quarantine", "f9-shader-dumps");
            var targetDir = Path.Combine(quarantineBase, stamp);
            var suffix = 2;
            while (Directory.Exists(targetDir))
            {
                targetDir = Path.Combine(quarantineBase, $"{stamp}-{suffix++}");
            }
            Directory.CreateDirectory(targetDir);

            var archivedBins = 0;
            foreach (var stem in stems)
            {
                var binPath = Path.Combine(shaderFixesDir, stem + ".bin");
                var asmPath = Path.Combine(shaderFixesDir, stem + ".asm.txt");
                if (File.Exists(binPath))
                {
                    File.Move(binPath, Path.Combine(targetDir, stem + ".bin"), overwrite: true);
                    archivedBins++;
                }
                if (File.Exists(asmPath))
                {
                    File.Move(asmPath, Path.Combine(targetDir, stem + ".asm.txt"), overwrite: true);
                }
            }

            foreach (var summaryName in F9DumpSummaryFiles)
            {
                var summaryPath = Path.Combine(shaderFixesDir, summaryName);
                if (File.Exists(summaryPath))
                {
                    File.Move(summaryPath, Path.Combine(targetDir, summaryName), overwrite: true);
                }
            }

            return archivedBins;
        }
        catch
        {
            return 0;
        }
    }

    private static List<string> FindF9ShaderDumpStems(string gameDirectory, out string shaderFixesDir)
    {
        shaderFixesDir = string.Empty;
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return result;
        }

        try
        {
            var full = Path.GetFullPath(gameDirectory.Trim());
            var candidateDir = Path.Combine(full, "ShaderFixes");
            if (!Directory.Exists(candidateDir))
            {
                return result;
            }

            shaderFixesDir = candidateDir;
            var fileSet = Directory.EnumerateFiles(candidateDir)
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrEmpty(n))
                .ToHashSet(StringComparer.OrdinalIgnoreCase)!;

            foreach (var fileName in fileSet)
            {
                if (fileName is null)
                {
                    continue;
                }

                var m = F9DumpBinRegex.Match(fileName);
                if (!m.Success)
                {
                    continue;
                }

                var stem = m.Groups[1].Value;
                // Must have companion <stem>.asm.txt written by F9 frame shader dump,
                // and must NOT have any user-authored <stem>.txt or <stem>_replace.txt / _replace.bin fix.
                if (fileSet.Contains(stem + ".asm.txt")
                    && !fileSet.Contains(stem + ".txt")
                    && !fileSet.Contains(stem + "_replace.txt")
                    && !fileSet.Contains(stem + "_replace.bin"))
                {
                    result.Add(stem);
                }
            }
        }
        catch
        {
            // Ignore read permission errors during passive inspection.
        }

        return result;
    }

    private static bool WriteIfDifferent(string path, byte[] expected)
    {
        if (File.Exists(path))
        {
            try
            {
                if (File.ReadAllBytes(path).AsSpan().SequenceEqual(expected))
                {
                    return false;
                }
            }
            catch
            {
                // Rewrite below.
            }
        }

        AtomicReplaceFile(path, expected);
        return true;
    }

    public string ValidateGameDirectory(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            throw new InvalidOperationException("请先选择包含 ZenlessZoneZero.exe 的游戏目录。");
        }

        var full = Path.GetFullPath(gameDirectory.Trim());
        if (!File.Exists(Path.Combine(full, GameLauncherService.GameExeName)))
        {
            throw new InvalidOperationException($"所选目录里找不到 {GameLauncherService.GameExeName}。");
        }

        var hasDllOrStash = File.Exists(Path.Combine(full, "d3d12.dll"))
            || ProjectBunnyRuntimeService.HasStashedRuntime(full);
        if (!File.Exists(Path.Combine(full, "d3dx.ini")) || !hasDllOrStash)
        {
            throw new InvalidOperationException("游戏目录需要先安装 Project Bunny DX12（缺少 d3dx.ini 或 d3d12.dll）。");
        }

        return full;
    }

    public static bool NeedsElevationForDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        try
        {
            var probeDir = Path.GetFullPath(directory.Trim());
            while (!string.IsNullOrEmpty(probeDir) && !Directory.Exists(probeDir))
            {
                var parent = Path.GetDirectoryName(probeDir);
                if (string.Equals(parent, probeDir, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                probeDir = parent ?? string.Empty;
            }

            if (string.IsNullOrEmpty(probeDir) || !Directory.Exists(probeDir))
            {
                return false;
            }

            var probe = Path.Combine(probeDir, $".pbmm-write-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public bool NeedsElevation(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            return false;
        }

        try
        {
            var probe = Path.Combine(gameDirectory, $".pbmm-write-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);

            var iniPath = Path.Combine(gameDirectory, "d3dx.ini");
            if (File.Exists(iniPath))
            {
                using var fs = new FileStream(iniPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            }

            if (!string.IsNullOrWhiteSpace(_installedModsDirectory) && NeedsElevationForDirectory(_installedModsDirectory))
            {
                return true;
            }

            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public GameHealthReport InspectHealth(string gameDirectory)
    {
        var issues = new List<string>();
        var pids = _launcher.GetRunningGamePids();

        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            issues.Add("未配置有效的游戏目录。");
            return new GameHealthReport(gameDirectory ?? string.Empty, false, false, false, false, false, false, false, pids, false, false, issues);
        }

        var full = Path.GetFullPath(gameDirectory.Trim());
        var hasExe = File.Exists(Path.Combine(full, GameLauncherService.GameExeName));
        var dllPath = Path.Combine(full, "d3d12.dll");
        var hasDll = File.Exists(dllPath);
        var hasStashed = !hasDll && ProjectBunnyRuntimeService.HasStashedRuntime(full);
        var dllKind = hasDll ? ProjectBunnyRuntimeService.IdentifyDllFile(dllPath) : RuntimeDllKind.Missing;
        var iniPath = Path.Combine(full, "d3dx.ini");
        var hasIni = File.Exists(iniPath);

        if (!hasExe) issues.Add($"缺少 {GameLauncherService.GameExeName}");
        if (!hasDll && !hasStashed)
        {
            issues.Add("缺少 Project Bunny d3d12.dll，请一键安装 DX12 运行时");
        }
        else if (hasDll && dllKind == RuntimeDllKind.ThirdPartyOrUnknown)
        {
            issues.Add("游戏目录中的 d3d12.dll 不是 Project Bunny DX12 加载器（可能是原生或第三方代理 DLL），请安装/替换");
        }
        else if (hasDll && dllKind == RuntimeDllKind.ProjectBunnyLegacy)
        {
            issues.Add("游戏目录中的 Project Bunny d3d12.dll 为旧版（缺少 v3 PreSkin / NativePaletteViews 支持），建议升级");
        }
        if (!hasIni) issues.Add("缺少 d3dx.ini");

        var hasNativePalette = false;
        var hasReserveSlots = false;
        var hasForwardSlashes = false;
        var hasHunting = false;
        var isModKeysLockedConfigured = false;
        var isForegroundGuardConfigured = false;
        var isVerboseDx12LoggingConfigured = false;
        var activeModCount = 0;
        if (hasIni)
        {
            try
            {
                var iniText = D3dxIniParser.DecodeUtf8(File.ReadAllBytes(iniPath));
                hasNativePalette = D3dxIniParser.HasNativePaletteGate(iniText);
                hasReserveSlots = D3dxIniParser.HasReserveDirectDrawSlots(iniText);
                hasForwardSlashes = D3dxIniParser.HasForwardSlashIncludes(iniText);
                hasHunting = D3dxIniParser.HasHuntingEnabled(iniText);
                isModKeysLockedConfigured = D3dxIniParser.IsModKeysLocked(iniText);
                isForegroundGuardConfigured = D3dxIniParser.HasCheckForegroundWindow(iniText);
                isVerboseDx12LoggingConfigured = D3dxIniParser.IsVerboseDebugLoggingEnabled(iniText);
                activeModCount = D3dxIniParser.GetRawIncludePaths(iniText)
                    .Count(p => !IsSystemManagedInclude(p));

                if (!hasNativePalette)
                {
                    if (activeModCount > 0)
                    {
                        issues.Add($"当前处于抓帧调试模式（descriptor_native_palette_views = 0），但仍有 {activeModCount} 个 Mod 处于启用状态，进图易触发 GPU 崩溃且会污染抓帧；建议重新开启安全隔离抓帧或关闭抓帧模式");
                    }
                    else
                    {
                        issues.Add(hasHunting
                            ? "当前处于安全隔离抓帧模式（descriptor_native_palette_views = 0，已无挂载 Mod），抓帧完成后请关闭以自动恢复已暂挂 Mod 与满血 v3 性能"
                            : "d3dx.ini 未启用 [DX12Gates] descriptor_native_palette_views = 1（v3 Mod 推荐开启）");
                    }
                }
                else if (!hasReserveSlots)
                {
                    issues.Add("d3dx.ini 未启用 [System] reserve_direct_draw_slots = 1");
                }

                if (hasForwardSlashes) issues.Add("d3dx.ini 的 [Include] 中包含正斜杠 '/'，可能导致资源读取失败");
            }
            catch (Exception ex)
            {
                issues.Add($"读取 d3dx.ini 失败：{ex.Message}");
            }
        }

        var f9DumpResidueCount = CountF9ShaderDumpResidue(full);
        if (f9DumpResidueCount > 0)
        {
            issues.Add($"ShaderFixes 目录存在 {f9DumpResidueCount} 个 F9 导出的原版着色器 .bin 残留（会屏蔽 ShaderRegex 导致 UI/角色/反虚化 Mod 失效），执行热重载、启用 Mod 或关闭抓帧模式时将自动归档清理");
        }

        var suspendedCount = ReadSuspendedCaptureIncludes(full).Count;

        var isHotReloadReady = false;
        bool? liveFrameCaptureReady = null;
        bool? liveSkinProbeSupported = null;
        bool? liveModKeysLocked = null;
        bool? liveCheckForegroundWindow = null;
        if (hasExe && pids.Count == 1)
        {
            var status = _pipeClient.QueryStatus(pids[0], Path.Combine(full, GameLauncherService.GameExeName));
            isHotReloadReady = status.IsConnected && !status.ReloadBusy;
            liveFrameCaptureReady = status.LiveFrameCaptureReady;
            liveSkinProbeSupported = status.LiveSkinProbeSupported;
            liveModKeysLocked = status.LiveModKeysLocked;
            liveCheckForegroundWindow = status.LiveCheckForegroundWindow;
        }

        var valid = hasExe && (hasDll || hasStashed) && hasIni;
        var needsElevation = valid && NeedsElevation(full);
        var isCaptureModeConfigured = hasIni && !hasNativePalette;
        var requiresRestartForGateChange = valid
            && pids.Count > 0
            && liveFrameCaptureReady.HasValue
            && liveFrameCaptureReady.Value != isCaptureModeConfigured;
        var needsRuntimeInstall = hasExe && (!hasIni || (!hasDll && !hasStashed) || (hasDll && dllKind != RuntimeDllKind.ProjectBunnyV3));

        return new GameHealthReport(
            full,
            valid,
            hasExe,
            hasDll,
            hasIni,
            hasNativePalette,
            hasReserveSlots,
            hasForwardSlashes,
            pids,
            isHotReloadReady,
            needsElevation,
            issues,
            IsCaptureModeConfigured: isCaptureModeConfigured,
            HasHuntingEnabled: hasHunting,
            LiveFrameCaptureReady: liveFrameCaptureReady,
            RequiresRestartForGateChange: requiresRestartForGateChange,
            InstalledDllKind: dllKind,
            NeedsRuntimeInstall: needsRuntimeInstall,
            SuspendedCaptureModCount: suspendedCount,
            ActiveModCount: activeModCount,
            LiveSkinProbeSupported: liveSkinProbeSupported,
            HasStashedRuntime: hasStashed,
            IsModKeysLockedConfigured: isModKeysLockedConfigured,
            LiveModKeysLocked: liveModKeysLocked,
            IsForegroundWindowGuardConfigured: isForegroundGuardConfigured,
            LiveCheckForegroundWindow: liveCheckForegroundWindow,
            IsVerboseDx12LoggingConfigured: isVerboseDx12LoggingConfigured);
    }

    public IReadOnlyList<Dx12ModItem> ListMods(string gameDirectory, string? pendingModsDirectory = null)
    {
        var game = ValidateGameDirectory(gameDirectory);
        var mainBytes = File.ReadAllBytes(Path.Combine(game, "d3dx.ini"));
        var mainText = D3dxIniParser.DecodeUtf8(mainBytes);
        var active = D3dxIniParser.GetActiveIncludeKeys(mainText);

        var pendingByInstalledId = new Dictionary<string, PendingModEntry>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(pendingModsDirectory) && Directory.Exists(pendingModsDirectory))
        {
            try
            {
                var staging = new StagingQueueService();
                foreach (var p in staging.ScanPendingMods(pendingModsDirectory))
                {
                    if (!string.IsNullOrWhiteSpace(p.InstalledModId))
                    {
                        pendingByInstalledId.TryAdd(p.InstalledModId, p);
                    }
                }
            }
            catch
            {
                // Ignore pending fallback scan errors.
            }
        }

        var mods = new List<Dx12ModItem>();
        var seenIncludeKeys = new HashSet<string>(StringComparer.Ordinal);
        var includedHashes = new HashSet<string>(StringComparer.Ordinal);
        var catalog = LoadCharacterCatalog();
        var overrides = LoadCharacterOverrides(game);
        var loadedProfiles = _profileService.LoadAllProfiles();

        var managedRoot = GetModsRoot(game);
        if (Directory.Exists(managedRoot))
        {
            var directories = Directory.GetDirectories(managedRoot);
            // Small libraries rarely amortize building an index. A large library
            // without any usable override targets still skips index construction.
            const int indexThreshold = 20;
            Func<string, SkinMatchResult?> identifySkin = directories.Length >= indexThreshold
                ? new CharacterProfileService.ScanMatcher(loadedProfiles).Identify
                : ini => _profileService.IdentifyModSkin(ini, loadedProfiles);
            foreach (var modDir in directories.OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var recordPath = Path.Combine(modDir, InstallRecordName);
                var identifier = Path.GetFileName(modDir);
                if (!File.Exists(recordPath) || !ModIdRegex.IsMatch(identifier))
                {
                    continue;
                }

                try
                {
                    var record = JsonSerializer.Deserialize<InstallRecord>(File.ReadAllText(recordPath), JsonOptions);
                    if (record is null || string.IsNullOrWhiteSpace(record.Entry))
                    {
                        continue;
                    }

                    var validatedEntry = D3dxIniParser.ValidateMemberPath(record.Entry);
                    var iniPath = Path.Combine(modDir, validatedEntry.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(iniPath))
                    {
                        continue;
                    }

                    var relative = BuildIncludePath(game, iniPath);
                    var normRel = D3dxIniParser.NormalizeIncludeKey(relative);
                    seenIncludeKeys.Add(normRel);

                    var iniBytes = File.ReadAllBytes(iniPath);
                    var iniText = D3dxIniParser.DecodeUtf8(iniBytes);
                    var entryHash = ComputeSha256Hex(iniBytes);
                    includedHashes.Add(entryHash);

                    var isV3 = D3dxIniParser.HasV3PreSkinMarker(iniText);
                    var hotkeys = D3dxIniParser.ExtractHotkeys(iniText);
                    var isExplicitUtility = string.Equals(record.Category?.Trim(), "Utility", StringComparison.OrdinalIgnoreCase)
                        || iniText.Contains("Converter V4 UI / 2D Texture Pack", StringComparison.OrdinalIgnoreCase);
                    var skinMatch = isExplicitUtility ? null : identifySkin(iniText);

                    catalog.TryGetValue(entryHash, out var known);
                    var rawCharacter = overrides.GetValueOrDefault(identifier)
                        ?? known?.Character
                        ?? (string.IsNullOrWhiteSpace(record.Character) ? null : record.Character)
                        ?? skinMatch?.CharacterName
                        ?? Uncategorized;

                    var canonicalChar = ZzzCharacterRegistry.Resolve(rawCharacter)
                        ?? (skinMatch is not null ? ZzzCharacterRegistry.Resolve(skinMatch.CharacterId) : null);
                    var characterId = canonicalChar?.Id ?? skinMatch?.CharacterId;
                    var character = canonicalChar?.NameZh ?? rawCharacter;
                    var category = DetectModCategory(record.Category, rawCharacter, iniText, modDir, skinMatch is not null || canonicalChar is not null);

                    var name = string.IsNullOrWhiteSpace(record.Character) && known is not null && !string.IsNullOrWhiteSpace(known.Name)
                        ? known.Name
                        : (record.Name ?? identifier);

                    pendingByInstalledId.TryGetValue(identifier, out var linkedPending);
                    var preview = FindPreviewImage(modDir) ?? linkedPending?.PreviewImagePath;
                    var sourceUrl = !string.IsNullOrWhiteSpace(record.SourceUrl)
                        ? record.SourceUrl
                        : linkedPending?.ProfileUrl;

                    mods.Add(new Dx12ModItem(
                        identifier,
                        name,
                        relative,
                        active.Contains(normRel),
                        character,
                        entryHash,
                        IsManual: false,
                        IsLegacy: false,
                        IsV3PreSkin: isV3,
                        InstalledDirectory: modDir,
                        PreviewImagePath: preview,
                        SourceUrl: sourceUrl,
                        Notes: record.Notes,
                        Hotkeys: hotkeys,
                        SkinId: skinMatch?.SkinId,
                        SkinName: skinMatch?.SkinName,
                        CharacterId: characterId,
                        Category: category));
                }
                catch
                {
                    // Skip malformed record without breaking full listing.
                }
            }
        }

        // Scan manually mounted includes in d3dx.ini to prevent hidden dual-mount conflicts.
        foreach (var rawInc in D3dxIniParser.GetRawIncludePaths(mainText))
        {
            var normInc = D3dxIniParser.NormalizeIncludeKey(rawInc);
            if (seenIncludeKeys.Contains(normInc) || IsSystemManagedInclude(rawInc))
            {
                continue;
            }

            string targetIni;
            var rawWin = D3dxIniParser.ToWindowsIncludePath(rawInc);
            var isRooted = Path.IsPathRooted(rawWin);
            if (isRooted)
            {
                try
                {
                    targetIni = Path.GetFullPath(rawWin);
                }
                catch
                {
                    continue;
                }

                if (!targetIni.EndsWith(".ini", StringComparison.OrdinalIgnoreCase) || !File.Exists(targetIni))
                {
                    continue;
                }
            }
            else
            {
                string validatedRel;
                try
                {
                    validatedRel = D3dxIniParser.ValidateMemberPath(rawInc);
                }
                catch
                {
                    continue;
                }

                targetIni = Path.GetFullPath(Path.Combine(game, validatedRel.Replace('/', Path.DirectorySeparatorChar)));
                if (!IsPathInside(game, targetIni) || !File.Exists(targetIni))
                {
                    continue;
                }
            }

            seenIncludeKeys.Add(normInc);
            var iniBytes = File.ReadAllBytes(targetIni);
            var iniText = D3dxIniParser.DecodeUtf8(iniBytes);
            var iniHash = ComputeSha256Hex(iniBytes);
            includedHashes.Add(iniHash);

            catalog.TryGetValue(iniHash, out var known);
            var isLegacy = normInc == LegacyIni;
            var identifier = isLegacy ? LegacyIni : $"{ManualPrefix}{normInc}";
            var overrideKey = GetCharacterOverrideKey(identifier, iniHash);
            var character = overrides.GetValueOrDefault(overrideKey) ?? known?.Character ?? Uncategorized;
            var winPath = D3dxIniParser.ToWindowsIncludePath(rawInc);
            var name = known?.Name ?? $"手动挂载 · {winPath}";
            var isV3 = D3dxIniParser.HasV3PreSkinMarker(iniText);
            var hotkeys = D3dxIniParser.ExtractHotkeys(iniText);

            mods.Add(new Dx12ModItem(
                identifier,
                name,
                winPath,
                Enabled: true,
                character,
                iniHash,
                IsManual: !isLegacy,
                IsLegacy: isLegacy,
                IsV3PreSkin: isV3,
                InstalledDirectory: Path.GetDirectoryName(targetIni),
                PreviewImagePath: null,
                Hotkeys: hotkeys));
        }

        // Keep unmounted legacy port.ini visible if not already imported.
        var legacyPath = Path.Combine(game, LegacyIni);
        if (File.Exists(legacyPath) && !seenIncludeKeys.Contains(LegacyIni))
        {
            var legacyBytes = File.ReadAllBytes(legacyPath);
            var legacyText = D3dxIniParser.DecodeUtf8(legacyBytes);
            var legacyHash = ComputeSha256Hex(legacyBytes);
            if (!includedHashes.Contains(legacyHash))
            {
                catalog.TryGetValue(legacyHash, out var known);
                var overrideKey = GetCharacterOverrideKey(LegacyIni, legacyHash);
                var character = overrides.GetValueOrDefault(overrideKey) ?? known?.Character ?? Uncategorized;
                var name = known?.Name ?? "手动安装 · port.ini";
                var isV3 = D3dxIniParser.HasV3PreSkinMarker(legacyText);
                var hotkeys = D3dxIniParser.ExtractHotkeys(legacyText);

                mods.Add(new Dx12ModItem(
                    LegacyIni,
                    name,
                    LegacyIni,
                    Enabled: false,
                    character,
                    legacyHash,
                    IsManual: false,
                    IsLegacy: true,
                    IsV3PreSkin: isV3,
                    InstalledDirectory: game,
                    PreviewImagePath: null,
                    Hotkeys: hotkeys));
            }
        }

        return mods
            .OrderBy(m => m.Character == Uncategorized)
            .ThenBy(m => m.Character, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void SetCharacterOverride(string gameDirectory, Dx12ModItem mod, string character)
    {
        var game = ValidateGameDirectory(gameDirectory);
        character = character.Trim();
        if (character.Length > 60 || character.Any(c => c < 32))
        {
            throw new ArgumentException("角色名称最多 60 个字符且不能包含控制字符。");
        }

        var path = GetCharacterOverrideFile(game);
        var values = LoadCharacterOverrides(game);
        var key = GetCharacterOverrideKey(mod.Id, mod.EntryHash);
        if (string.IsNullOrEmpty(character))
        {
            values.Remove(key);
        }
        else
        {
            values[key] = character;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(values, JsonOptions));
        AtomicReplaceFile(path, jsonBytes);
    }

    public IReadOnlyList<Dx12ModItem> FindConflictingMods(string gameDirectory, Dx12ModItem target, IReadOnlyList<Dx12ModItem> allMods)
    {
        var game = Path.GetFullPath(gameDirectory);
        var targetIniPath = D3dxIniParser.ResolveIncludePath(game, target.IncludePath);
        var targetIniText = File.Exists(targetIniPath)
            ? D3dxIniParser.DecodeUtf8(File.ReadAllBytes(targetIniPath))
            : string.Empty;
        var targetDescriptors = string.IsNullOrEmpty(targetIniText)
            ? []
            : D3dxIniParser.ExtractOverrideTargetDescriptors(targetIniText, excludePassiveVariableProbes: true);
        var profiles = _profileService.LoadAllProfiles();
        var targetSkin = _profileService.IdentifyModSkin(targetIniText, profiles);

        var targetNorm = D3dxIniParser.NormalizeIncludeKey(target.IncludePath);
        var targetDirFull = Path.GetDirectoryName(targetIniPath) ?? string.Empty;
        var inManagedDir = !target.IsManual && !target.IsLegacy;

        var conflicts = new List<Dx12ModItem>();
        foreach (var other in allMods)
        {
            if (!other.Enabled || other.Id == target.Id)
            {
                continue;
            }

            var otherNorm = D3dxIniParser.NormalizeIncludeKey(other.IncludePath);
            if (otherNorm == targetNorm)
            {
                continue;
            }

            var otherIniPath = D3dxIniParser.ResolveIncludePath(game, other.IncludePath);
            var otherDirFull = Path.GetDirectoryName(otherIniPath) ?? string.Empty;
            var sameManagedFolder = inManagedDir
                && !other.IsManual && !other.IsLegacy
                && !string.IsNullOrEmpty(targetDirFull)
                && string.Equals(otherDirFull, targetDirFull, StringComparison.OrdinalIgnoreCase);
            var sameCharacter = !target.IsUtility && !other.IsUtility
                && target.Character != Uncategorized
                && string.Equals(other.Character, target.Character, StringComparison.Ordinal);

            var otherIniText = File.Exists(otherIniPath)
                ? D3dxIniParser.DecodeUtf8(File.ReadAllBytes(otherIniPath))
                : string.Empty;
            var otherDescriptors = string.IsNullOrEmpty(otherIniText)
                ? []
                : D3dxIniParser.ExtractOverrideTargetDescriptors(otherIniText, excludePassiveVariableProbes: true);

            var distinctOfficialSkins = false;
            var sameOfficialSkin = false;
            if (sameCharacter && !sameManagedFolder)
            {
                var otherSkin = _profileService.IdentifyModSkin(otherIniText, profiles);
                if (targetSkin is not null
                    && otherSkin is not null
                    && targetSkin.CharacterId.Equals(otherSkin.CharacterId, StringComparison.OrdinalIgnoreCase))
                {
                    distinctOfficialSkins = !targetSkin.SkinId.Equals(otherSkin.SkinId, StringComparison.OrdinalIgnoreCase);
                    sameOfficialSkin = !distinctOfficialSkins;
                }
            }

            var sharedHashes = D3dxIniParser.HasConflictingOverrideTargets(
                targetDescriptors,
                otherDescriptors,
                allowDistinctSkinGuardedPureTex: distinctOfficialSkins);

            // Skin-aware coexistence: if both mods match known distinct skins of the same character
            // and have no conflicting override targets (ignoring mutually-guarded `$pb_skin_active` shared Face/Hair PureTex),
            // allow them to remain enabled simultaneously.
            if (distinctOfficialSkins && !sharedHashes)
            {
                continue;
            }

            // Disjoint-part coexistence: if both mods match the same known official skin and expose concrete
            // non-overlapping override targets (e.g. a Body outfit mod + a separate Hair/Face/Weapon mod),
            // allow them to coexist instead of disabling purely on `sameCharacter`.
            // Keep the `sameCharacter` fallback when either mod has unknown/unmatched hashes or no extractable targets.
            var disjointPartsOnKnownSkin = sameOfficialSkin
                && targetDescriptors.Count > 0
                && otherDescriptors.Count > 0
                && !sharedHashes;
            if (disjointPartsOnKnownSkin)
            {
                continue;
            }

            if (sameManagedFolder || sameCharacter || sharedHashes)
            {
                conflicts.Add(other);
            }
        }

        return conflicts;
    }

    /// <summary>
    /// When enabling a mod that targets a distinct official skin of the same character as an already-enabled mod,
    /// if the ONLY conflict between them is unguarded shared PureTex sections (e.g. legacy v3/v4 Face/Hair PureTex
    /// lacking <c>if $pb_skin_active == 1</c>), automatically upgrades the affected INI(s) in-place with
    /// <c>$pb_skin_active</c> guards so both distinct skins can coexist without double-drawn face/hair flickering.
    /// </summary>
    private void TryAutoGuardDistinctSkinPureTexConflicts(string game, Dx12ModItem target, IReadOnlyList<Dx12ModItem> allMods)
    {
        if (target.IsUtility || target.Character == Uncategorized || string.IsNullOrWhiteSpace(target.IncludePath))
        {
            return;
        }

        var targetIniPath = D3dxIniParser.ResolveIncludePath(game, target.IncludePath);
        if (!IsManagedOrGamePath(game, targetIniPath) || !File.Exists(targetIniPath))
        {
            return;
        }

        var targetIniText = D3dxIniParser.DecodeUtf8(File.ReadAllBytes(targetIniPath));
        var profiles = _profileService.LoadAllProfiles();
        var targetSkin = _profileService.IdentifyModSkin(targetIniText, profiles);
        if (targetSkin is null)
        {
            return;
        }

        var targetNorm = D3dxIniParser.NormalizeIncludeKey(target.IncludePath);
        var targetDirFull = Path.GetDirectoryName(targetIniPath) ?? string.Empty;
        var inManagedDir = !target.IsManual && !target.IsLegacy;

        var targetDesc = D3dxIniParser.ExtractOverrideTargetDescriptors(targetIniText, excludePassiveVariableProbes: true);
        var targetUpgradedText = ConverterV4.Emit.V4IniCodeGenerator.UpgradeInstalledIniWithSkinActiveGuard(targetIniText);
        var targetChanged = !string.Equals(targetUpgradedText, targetIniText, StringComparison.Ordinal);
        var targetUpgradedDesc = targetChanged
            ? D3dxIniParser.ExtractOverrideTargetDescriptors(targetUpgradedText, excludePassiveVariableProbes: true)
            : targetDesc;

        var pendingWrites = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var other in allMods)
        {
            if (!other.Enabled || other.Id == target.Id || other.IsUtility)
            {
                continue;
            }
            if (!string.Equals(other.Character, target.Character, StringComparison.Ordinal))
            {
                continue;
            }

            var otherNorm = D3dxIniParser.NormalizeIncludeKey(other.IncludePath);
            if (otherNorm == targetNorm)
            {
                continue;
            }
            var otherIniPath = D3dxIniParser.ResolveIncludePath(game, other.IncludePath);
            var otherDirFull = Path.GetDirectoryName(otherIniPath) ?? string.Empty;
            if (inManagedDir
                && !other.IsManual && !other.IsLegacy
                && !string.IsNullOrEmpty(targetDirFull)
                && string.Equals(otherDirFull, targetDirFull, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!IsManagedOrGamePath(game, otherIniPath) || !File.Exists(otherIniPath))
            {
                continue;
            }

            var otherIniText = pendingWrites.TryGetValue(otherIniPath, out var stagedOther)
                ? stagedOther
                : D3dxIniParser.DecodeUtf8(File.ReadAllBytes(otherIniPath));
            var otherSkin = _profileService.IdentifyModSkin(otherIniText, profiles);
            if (otherSkin is null
                || !targetSkin.CharacterId.Equals(otherSkin.CharacterId, StringComparison.OrdinalIgnoreCase)
                || targetSkin.SkinId.Equals(otherSkin.SkinId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var otherDesc = D3dxIniParser.ExtractOverrideTargetDescriptors(otherIniText, excludePassiveVariableProbes: true);
            if (!D3dxIniParser.HasConflictingOverrideTargets(targetDesc, otherDesc, allowDistinctSkinGuardedPureTex: true))
            {
                continue;
            }

            var otherUpgradedText = ConverterV4.Emit.V4IniCodeGenerator.UpgradeInstalledIniWithSkinActiveGuard(otherIniText);
            var otherChanged = !string.Equals(otherUpgradedText, otherIniText, StringComparison.Ordinal);
            var otherUpgradedDesc = otherChanged
                ? D3dxIniParser.ExtractOverrideTargetDescriptors(otherUpgradedText, excludePassiveVariableProbes: true)
                : otherDesc;

            if (!targetChanged && !otherChanged)
            {
                continue;
            }

            // Only commit in-place upgrade when upgrading eliminates ALL override conflicts between the two distinct skins.
            if (!D3dxIniParser.HasConflictingOverrideTargets(targetUpgradedDesc, otherUpgradedDesc, allowDistinctSkinGuardedPureTex: true))
            {
                if (targetChanged)
                {
                    pendingWrites[targetIniPath] = targetUpgradedText;
                    targetDesc = targetUpgradedDesc;
                }
                if (otherChanged)
                {
                    pendingWrites[otherIniPath] = otherUpgradedText;
                }
            }
        }

        foreach (var (path, newText) in pendingWrites)
        {
            File.WriteAllText(path, newText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }

    public ModOperationResult InstallZip(
        string gameDirectory,
        string zipPath,
        bool enableAfterInstall = false,
        string? sourceUrl = null,
        string? previewImageSourcePath = null,
        string? notes = null,
        bool overwriteExisting = false,
        bool autoDisableConflicts = true)
    {
        var game = ValidateGameDirectory(gameDirectory);
        var archiveExt = Path.GetExtension(zipPath);
        var isSupportedArchive = archiveExt.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || archiveExt.Equals(".7z", StringComparison.OrdinalIgnoreCase)
            || archiveExt.Equals(".rar", StringComparison.OrdinalIgnoreCase);
        if (!File.Exists(zipPath) || !isSupportedArchive)
        {
            throw new InvalidOperationException("只能导入存在的 DX12 Mod 安装包（支持 .zip / .7z / .rar）。");
        }

        return ExecuteWithLock(game, () =>
        {
            var storeMods = GetModsRoot(game);
            Directory.CreateDirectory(storeMods);
            using var archiveSession = PackageArchiveSession.Open(zipPath, storeMods);
            var pkg = InspectPackage(archiveSession.Members, Path.GetFileNameWithoutExtension(zipPath));

            var destination = Path.Combine(storeMods, pkg.Id);
            var existingExists = Directory.Exists(destination);
            if (existingExists && !overwriteExisting)
            {
                throw new InvalidOperationException($"{pkg.Name} 已安装。可直接在列表中启用或禁用。");
            }

            string? supersededDir = null;
            if (overwriteExisting && !existingExists)
            {
                var oppositeId = pkg.Id.EndsWith("-v4", StringComparison.OrdinalIgnoreCase)
                    ? pkg.Id[..^3] + "-v3"
                    : (pkg.Id.EndsWith("-v3", StringComparison.OrdinalIgnoreCase) ? pkg.Id[..^3] + "-v4" : null);
                if (oppositeId is not null)
                {
                    var candidateSuperseded = Path.Combine(storeMods, oppositeId);
                    if (Directory.Exists(candidateSuperseded))
                    {
                        supersededDir = candidateSuperseded;
                    }
                }
            }

            var entryBytes = pkg.Assets[pkg.EntryRelativePosix].ReadBytes();
            var entryHash = ComputeSha256Hex(entryBytes);
            var record = new InstallRecord
            {
                Name = pkg.Name,
                Entry = pkg.EntryRelativePosix,
                EntryHash = entryHash,
                Character = string.IsNullOrWhiteSpace(pkg.Character) ? null : pkg.Character,
                Category = string.IsNullOrWhiteSpace(pkg.Category) ? null : pkg.Category,
                SourceUrl = !string.IsNullOrWhiteSpace(sourceUrl) ? sourceUrl.Trim() : pkg.SourceUrl,
                Notes = !string.IsNullOrWhiteSpace(notes) ? notes.Trim() : pkg.Notes
            };

            var mainPath = Path.Combine(game, "d3dx.ini");
            var mainBytes = File.ReadAllBytes(mainPath);
            var mainText = D3dxIniParser.DecodeUtf8(mainBytes);
            var activeIncludeKeys = D3dxIniParser.GetActiveIncludeKeys(mainText);
            var wasAlreadyEnabled = false;
            string? supersededIncluded = null;
            if (existingExists)
            {
                var oldEntryRel = pkg.EntryRelativePosix;
                var oldRecordPath = Path.Combine(destination, InstallRecordName);
                if (File.Exists(oldRecordPath))
                {
                    try
                    {
                        var oldRec = JsonSerializer.Deserialize<InstallRecord>(File.ReadAllText(oldRecordPath), JsonOptions);
                        if (!string.IsNullOrWhiteSpace(oldRec?.Entry))
                        {
                            oldEntryRel = oldRec.Entry;
                        }
                    }
                    catch { }
                }
                var oldDestEntry = Path.Combine(destination, oldEntryRel.Replace('/', Path.DirectorySeparatorChar));
                var oldIncluded = BuildIncludePath(game, oldDestEntry);
                wasAlreadyEnabled = activeIncludeKeys.Contains(D3dxIniParser.NormalizeIncludeKey(oldIncluded));
            }
            else if (supersededDir is not null)
            {
                var supEntryRel = pkg.EntryRelativePosix;
                var supRecordPath = Path.Combine(supersededDir, InstallRecordName);
                if (File.Exists(supRecordPath))
                {
                    try
                    {
                        var supRec = JsonSerializer.Deserialize<InstallRecord>(File.ReadAllText(supRecordPath), JsonOptions);
                        if (!string.IsNullOrWhiteSpace(supRec?.Entry))
                        {
                            supEntryRel = supRec.Entry;
                        }
                    }
                    catch { }
                }
                var supDestEntry = Path.Combine(supersededDir, supEntryRel.Replace('/', Path.DirectorySeparatorChar));
                supersededIncluded = BuildIncludePath(game, supDestEntry);
                wasAlreadyEnabled = activeIncludeKeys.Contains(D3dxIniParser.NormalizeIncludeKey(supersededIncluded));
            }
            var legacyPath = Path.Combine(game, LegacyIni);
            var adopt = !existingExists
                && activeIncludeKeys.Contains(LegacyIni)
                && File.Exists(legacyPath)
                && File.ReadAllBytes(legacyPath).AsSpan().SequenceEqual(entryBytes);

            if (adopt && _launcher.GetRunningGamePids().Count > 0)
            {
                throw new InvalidOperationException("请先完全退出《绝区零》，再接管现有的 port.ini 启用状态。");
            }

            Directory.CreateDirectory(storeMods);
            var stage = Path.Combine(storeMods, ".import-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                foreach (var (relPosix, entry) in pkg.Assets)
                {
                    var target = Path.Combine(stage, relPosix.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.WriteToFile(target);
                }

                if (!string.IsNullOrWhiteSpace(previewImageSourcePath)
                    && File.Exists(previewImageSourcePath)
                    && FindPreviewImage(stage) is null)
                {
                    var ext = Path.GetExtension(previewImageSourcePath);
                    if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
                    File.Copy(previewImageSourcePath, Path.Combine(stage, "preview" + ext.ToLowerInvariant()), overwrite: true);
                }

                File.WriteAllText(
                    Path.Combine(stage, InstallRecordName),
                    JsonSerializer.Serialize(record, JsonOptions),
                    new UTF8Encoding(false));

                string? backupDir = null;
                if (existingExists)
                {
                    foreach (var preservedFile in Directory.EnumerateFiles(destination, ".*.json", SearchOption.TopDirectoryOnly))
                    {
                        var fName = Path.GetFileName(preservedFile);
                        if (fName.Equals(InstallRecordName, StringComparison.OrdinalIgnoreCase)) continue;
                        var stageTarget = Path.Combine(stage, fName);
                        if (!File.Exists(stageTarget))
                        {
                            File.Copy(preservedFile, stageTarget);
                        }
                    }

                    backupDir = Path.Combine(storeMods, ".overwrite-bak-" + Guid.NewGuid().ToString("N"));
                    Directory.Move(destination, backupDir);
                }
                else if (supersededDir is not null && Directory.Exists(supersededDir))
                {
                    foreach (var preservedFile in Directory.EnumerateFiles(supersededDir, ".*.json", SearchOption.TopDirectoryOnly))
                    {
                        var fName = Path.GetFileName(preservedFile);
                        if (fName.Equals(InstallRecordName, StringComparison.OrdinalIgnoreCase)
                            || fName.Equals(".conversion-report.json", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        var stageTarget = Path.Combine(stage, fName);
                        if (!File.Exists(stageTarget))
                        {
                            File.Copy(preservedFile, stageTarget);
                        }
                    }
                }

                try
                {
                    Directory.Move(stage, destination);
                }
                catch
                {
                    if (backupDir is not null && Directory.Exists(backupDir) && !Directory.Exists(destination))
                    {
                        try { Directory.Move(backupDir, destination); } catch { }
                    }
                    throw;
                }

                if (backupDir is not null && Directory.Exists(backupDir))
                {
                    try { Directory.Delete(backupDir, recursive: true); } catch { }
                }

                if (supersededDir is not null && Directory.Exists(supersededDir))
                {
                    if (!string.IsNullOrWhiteSpace(supersededIncluded) && wasAlreadyEnabled)
                    {
                        var cleanedBytes = D3dxIniParser.ChangeIncludeBytes(mainBytes, supersededIncluded, enabled: false);
                        SaveD3dxConfig(game, mainBytes, cleanedBytes, allowLive: true);
                        mainBytes = cleanedBytes;
                        mainText = D3dxIniParser.DecodeUtf8(mainBytes);
                    }
                    try { Directory.Delete(supersededDir, recursive: true); } catch { }
                }

                if (adopt)
                {
                    var destEntry = Path.Combine(destination, pkg.EntryRelativePosix.Replace('/', Path.DirectorySeparatorChar));
                    var included = BuildIncludePath(game, destEntry);
                    var updated = D3dxIniParser.ChangeIncludeBytes(
                        D3dxIniParser.ChangeIncludeBytes(mainBytes, LegacyIni, enabled: false),
                        included,
                        enabled: true);
                    try
                    {
                        SaveD3dxConfig(game, mainBytes, updated, allowLive: false);
                    }
                    catch
                    {
                        Directory.Move(destination, stage);
                        throw;
                    }
                }
            }
            finally
            {
                if (Directory.Exists(stage))
                {
                    Directory.Delete(stage, recursive: true);
                }
            }

            var warnings = new List<string>();
            if (D3dxIniParser.HasV3PreSkinMarker(D3dxIniParser.DecodeUtf8(entryBytes))
                && !D3dxIniParser.HasNativePaletteGate(mainText))
            {
                warnings.Add("该 Mod 为 v3 单次 PreSkin 版本，请确认 d3dx.ini 已配置 [DX12Gates] descriptor_native_palette_views = 1。");
            }

            var actionVerb = (existingExists || supersededDir is not null) ? "已覆盖更新" : "已安装";
            if ((enableAfterInstall || wasAlreadyEnabled) && !adopt)
            {
                var enableRes = SetModEnabledCore(game, pkg.Id, enabling: true, autoDisableConflicts: autoDisableConflicts);
                var mergedWarnings = warnings.Concat(enableRes.Warnings ?? []).Distinct().ToList();
                return new ModOperationResult(
                    enableRes.Success,
                    $"{actionVerb} {pkg.Name}。{enableRes.Message}",
                    enableRes.DisabledConflicts,
                    mergedWarnings,
                    pkg.Id);
            }

            var baseMsg = adopt
                ? $"已导入并接管现有启用状态：{pkg.Name}"
                : $"{actionVerb}：{pkg.Name}。";
            if (warnings.Count > 0)
            {
                baseMsg += " 注意：" + string.Join(" ", warnings);
            }

            return new ModOperationResult(true, baseMsg, Warnings: warnings, InstalledModId: pkg.Id);
        });
    }

    public ModOperationResult ToggleMod(string gameDirectory, string modId, bool autoDisableConflicts = true)
    {
        var game = ValidateGameDirectory(gameDirectory);
        return ExecuteWithLock(game, () =>
        {
            var allMods = ListMods(game);
            var mod = allMods.FirstOrDefault(m => m.Id == modId)
                ?? throw new InvalidOperationException("列表里的 Mod 已变化，请刷新后重试。");
            return SetModEnabledCore(game, mod.Id, !mod.Enabled, autoDisableConflicts);
        });
    }

    public ModOperationResult SetModEnabled(string gameDirectory, string modId, bool enabled, bool autoDisableConflicts = true)
    {
        var game = ValidateGameDirectory(gameDirectory);
        return ExecuteWithLock(game, () => SetModEnabledCore(game, modId, enabled, autoDisableConflicts));
    }

    public ModOperationResult UpdateModMetadata(
        string gameDirectory,
        string modId,
        string? name = null,
        string? character = null,
        string? sourceUrl = null,
        string? notes = null,
        string? newPreviewImagePath = null)
    {
        var game = ValidateGameDirectory(gameDirectory);
        var allMods = ListMods(game);
        var mod = allMods.FirstOrDefault(m => m.Id == modId)
            ?? throw new InvalidOperationException($"找不到 ID 为 {modId} 的 Mod。");

        if (character is not null)
        {
            SetCharacterOverride(game, mod, character);
        }

        if (mod.IsManual || mod.IsLegacy)
        {
            return new ModOperationResult(true, $"已更新「{mod.Name}」的角色分组。（手动挂载 / port.ini 不包含托管清单目录，如需封面与链接建议通过 DX12 ZIP 导入。）");
        }

        return ExecuteWithLock(game, () =>
        {
            var managedDir = Path.GetFullPath(Path.Combine(GetModsRoot(game), mod.Id));
            var recordPath = Path.Combine(managedDir, InstallRecordName);
            if (!File.Exists(recordPath))
            {
                throw new InvalidOperationException("找不到 Mod 清单记录文件。");
            }

            var record = JsonSerializer.Deserialize<InstallRecord>(File.ReadAllText(recordPath), JsonOptions)
                ?? new InstallRecord();

            if (!string.IsNullOrWhiteSpace(name))
            {
                record.Name = name.Trim();
            }
            if (character is not null)
            {
                record.Character = string.IsNullOrWhiteSpace(character) ? null : character.Trim();
            }
            if (sourceUrl is not null)
            {
                record.SourceUrl = string.IsNullOrWhiteSpace(sourceUrl) ? null : sourceUrl.Trim();
            }
            if (notes is not null)
            {
                record.Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
            }

            if (!string.IsNullOrWhiteSpace(newPreviewImagePath) && File.Exists(newPreviewImagePath))
            {
                foreach (var oldPreview in PreviewFileNames)
                {
                    var oldPath = Path.Combine(managedDir, oldPreview);
                    if (File.Exists(oldPath)) File.Delete(oldPath);
                }
                var ext = Path.GetExtension(newPreviewImagePath).ToLowerInvariant();
                if (ext is not (".jpg" or ".jpeg" or ".png")) ext = ".jpg";
                File.Copy(newPreviewImagePath, Path.Combine(managedDir, "preview" + ext), overwrite: true);
            }

            AtomicReplaceFile(recordPath, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record, JsonOptions)));
            return new ModOperationResult(true, $"已保存「{record.Name ?? mod.Name}」的详情信息。");
        });
    }

    public ModOperationResult UninstallMod(string gameDirectory, string modId)
    {
        var game = ValidateGameDirectory(gameDirectory);
        return ExecuteWithLock(game, () =>
        {
            var allMods = ListMods(game);
            var mod = allMods.FirstOrDefault(m => m.Id == modId)
                ?? throw new InvalidOperationException($"找不到 ID 为 {modId} 的 Mod。");

            if (mod.IsLegacy)
            {
                var reloadHintLegacy = string.Empty;
                if (mod.Enabled)
                {
                    var disableRes = SetModEnabledCore(game, mod.Id, enabling: false);
                    reloadHintLegacy = " " + disableRes.Message;
                }

                var legacyIniPath = Path.GetFullPath(Path.Combine(game, LegacyIni));
                if (File.Exists(legacyIniPath))
                {
                    File.Delete(legacyIniPath);
                }
                return new ModOperationResult(true, $"已移除游戏根目录的旧版 {LegacyIni}（{mod.Name}）。{reloadHintLegacy}".Trim());
            }

            if (mod.IsManual)
            {
                var disableRes = SetModEnabledCore(game, mod.Id, enabling: false);
                return new ModOperationResult(true, $"已从 d3dx.ini 取消挂载手动配置：{mod.IncludePath}。{disableRes.Message}".Trim());
            }

            var managedRoot = GetModsRoot(game);
            var targetDir = Path.GetFullPath(Path.Combine(managedRoot, mod.Id));
            if (!IsPathInside(managedRoot, targetDir) || !Directory.Exists(targetDir))
            {
                throw new InvalidOperationException("目标 Mod 目录无效或不存在。");
            }

            var reloadHint = string.Empty;
            if (mod.Enabled)
            {
                var disableRes = SetModEnabledCore(game, mod.Id, enabling: false);
                reloadHint = " " + disableRes.Message;
            }

            Directory.Delete(targetDir, recursive: true);
            return new ModOperationResult(true, $"已卸载：{mod.Name}。{reloadHint}".Trim());
        });
    }

    public ModMigrationResult MigrateInstalledMods(
        string gameDirectory,
        string sourceModsDirectory,
        string targetModsDirectory)
    {
        var game = ValidateGameDirectory(gameDirectory);
        if (string.IsNullOrWhiteSpace(sourceModsDirectory) || string.IsNullOrWhiteSpace(targetModsDirectory))
        {
            return new ModMigrationResult(false, 0, 0, 0, "原目录或新目录路径无效。");
        }

        var sourceRoot = Path.GetFullPath(sourceModsDirectory.Trim());
        var targetRoot = Path.GetFullPath(targetModsDirectory.Trim());
        if (AreSameDirectory(sourceRoot, targetRoot))
        {
            return new ModMigrationResult(true, 0, 0, 0, "原目录与新目录相同，无需迁移。");
        }

        if (IsPathInside(sourceRoot, targetRoot) || IsPathInside(targetRoot, sourceRoot))
        {
            return new ModMigrationResult(false, 0, 0, 0, "新目录不能与原目录互相嵌套，请选择独立目录后再迁移。");
        }

        if (_launcher.GetRunningGamePids().Count > 0)
        {
            return new ModMigrationResult(false, 0, 0, 0, "请先完全退出《绝区零》，再迁移已安装的 Mod 目录。");
        }

        if (!Directory.Exists(sourceRoot))
        {
            return new ModMigrationResult(true, 0, 0, 0, "原目录不存在，无需迁移。");
        }

        return ExecuteWithLock(game, () =>
        {
            var candidates = Directory.GetDirectories(sourceRoot)
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
                .Where(d => ModIdRegex.IsMatch(Path.GetFileName(d)) && File.Exists(Path.Combine(d, InstallRecordName)))
                .ToList();

            if (candidates.Count == 0)
            {
                return new ModMigrationResult(true, 0, 0, 0, "原目录中没有需要迁移的已安装 Mod。");
            }

            Directory.CreateDirectory(targetRoot);

            var mainPath = Path.Combine(game, "d3dx.ini");
            var prevMainBytes = File.Exists(mainPath) ? File.ReadAllBytes(mainPath) : [];
            var updatedMainBytes = prevMainBytes;
            var rawActiveIncludes = prevMainBytes.Length > 0
                ? D3dxIniParser.GetRawIncludePaths(D3dxIniParser.DecodeUtf8(prevMainBytes))
                : [];

            var suspendedFile = GetCaptureSuspendedFilePath(game);
            var suspendedList = ReadSuspendedCaptureIncludes(game);
            var suspendedChanged = false;

            var userIniPath = Path.Combine(game, "d3dx_user.ini");
            var userIniChanged = false;
            var userIniText = File.Exists(userIniPath)
                ? D3dxIniParser.DecodeUtf8(File.ReadAllBytes(userIniPath))
                : string.Empty;

            var migratedCount = 0;
            var skippedCount = 0;
            var updatedIncludeCount = 0;
            var warnings = new List<string>();

            foreach (var srcDir in candidates)
            {
                var id = Path.GetFileName(srcDir);
                var destDir = Path.Combine(targetRoot, id);
                if (Directory.Exists(destDir))
                {
                    skippedCount++;
                    warnings.Add($"跳过 {id}：新目录中已存在同名文件夹（已保留原目录副本）。");
                    continue;
                }

                string? entryRel = null;
                try
                {
                    var record = JsonSerializer.Deserialize<InstallRecord>(
                        File.ReadAllText(Path.Combine(srcDir, InstallRecordName)),
                        JsonOptions);
                    if (!string.IsNullOrWhiteSpace(record?.Entry))
                    {
                        entryRel = D3dxIniParser.ValidateMemberPath(record.Entry);
                    }
                }
                catch
                {
                    // Move folder anyway even if metadata couldn't be parsed for include update.
                }

                try
                {
                    MoveDirectoryWithCrossVolumeFallback(srcDir, destDir);
                    migratedCount++;
                }
                catch (Exception ex)
                {
                    skippedCount++;
                    warnings.Add($"迁移 {id} 失败：{ex.Message}");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(entryRel))
                {
                    continue;
                }

                var entryWin = entryRel.Replace('/', Path.DirectorySeparatorChar);
                var oldIniFull = Path.GetFullPath(Path.Combine(srcDir, entryWin));
                var newIniFull = Path.GetFullPath(Path.Combine(destDir, entryWin));
                var newInclude = BuildIncludePath(game, newIniFull);

                // Replace any active include referencing the old INI path (relative or absolute).
                var matchedOldIncludes = rawActiveIncludes
                    .Where(raw => string.Equals(
                        D3dxIniParser.ResolveIncludePath(game, raw),
                        oldIniFull,
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (matchedOldIncludes.Count > 0)
                {
                    foreach (var oldRaw in matchedOldIncludes)
                    {
                        updatedMainBytes = D3dxIniParser.ChangeIncludeBytes(updatedMainBytes, oldRaw, enabled: false);
                    }
                    updatedMainBytes = D3dxIniParser.ChangeIncludeBytes(updatedMainBytes, newInclude, enabled: true);
                    updatedIncludeCount++;
                }

                // Update suspended capture-mode includes so exiting capture mode restores the new path.
                for (var i = 0; i < suspendedList.Count; i++)
                {
                    var resolved = D3dxIniParser.ResolveIncludePath(game, suspendedList[i]);
                    if (string.Equals(resolved, oldIniFull, StringComparison.OrdinalIgnoreCase))
                    {
                        suspendedList[i] = newInclude;
                        suspendedChanged = true;
                    }
                }

                // Preserve wardrobe/persist variable keys in d3dx_user.ini if namespace changed.
                if (!string.IsNullOrEmpty(userIniText))
                {
                    var oldNs = D3dxIniParser.ResolveUserConfigNamespace(game, oldIniFull);
                    var newNs = D3dxIniParser.ResolveUserConfigNamespace(game, newIniFull);
                    if (!string.Equals(oldNs, newNs, StringComparison.OrdinalIgnoreCase))
                    {
                        var oldPrefix = $@"$\{oldNs}\";
                        var newPrefix = $@"$\{newNs}\";
                        var replacedText = ReplaceUserIniNamespacePrefix(userIniText, oldPrefix, newPrefix);
                        if (!string.Equals(replacedText, userIniText, StringComparison.Ordinal))
                        {
                            userIniText = replacedText;
                            userIniChanged = true;
                        }
                    }
                }
            }

            if (prevMainBytes.Length > 0 && !updatedMainBytes.AsSpan().SequenceEqual(prevMainBytes))
            {
                SaveD3dxConfig(game, prevMainBytes, updatedMainBytes, allowLive: false);
            }

            if (suspendedChanged)
            {
                WriteSuspendedCaptureIncludes(suspendedFile, suspendedList);
            }

            if (userIniChanged)
            {
                var prevUserBytes = File.ReadAllBytes(userIniPath);
                AtomicReplaceFile(userIniPath, EncodeSameBom(prevUserBytes, userIniText));
            }

            var message = skippedCount == 0
                ? $"已迁移 {migratedCount} 个 Mod 到新目录（同步更新 {updatedIncludeCount} 条 d3dx.ini 引用）。"
                : $"已迁移 {migratedCount} 个 Mod（跳过 {skippedCount} 个，同步更新 {updatedIncludeCount} 条 d3dx.ini 引用）。{string.Join(" ", warnings)}";

            return new ModMigrationResult(
                Success: migratedCount > 0 || skippedCount == 0,
                MigratedCount: migratedCount,
                SkippedCount: skippedCount,
                UpdatedIncludeCount: updatedIncludeCount,
                Message: message,
                Warnings: warnings.Count > 0 ? warnings : null);
        });
    }

    private static void MoveDirectoryWithCrossVolumeFallback(string sourceDir, string destinationDir)
    {
        var srcRoot = Path.GetPathRoot(Path.GetFullPath(sourceDir));
        var dstRoot = Path.GetPathRoot(Path.GetFullPath(destinationDir));
        if (string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase))
        {
            Directory.Move(sourceDir, destinationDir);
            return;
        }

        CopyDirectoryRecursive(sourceDir, destinationDir);
        Directory.Delete(sourceDir, recursive: true);
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        try
        {
            Directory.CreateDirectory(destinationDir);
            foreach (var file in Directory.EnumerateFiles(sourceDir))
            {
                var targetFile = Path.Combine(destinationDir, Path.GetFileName(file));
                File.Copy(file, targetFile, overwrite: false);
            }

            foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
            {
                var targetSub = Path.Combine(destinationDir, Path.GetFileName(subDir));
                CopyDirectoryRecursive(subDir, targetSub);
            }
        }
        catch
        {
            if (Directory.Exists(destinationDir))
            {
                try { Directory.Delete(destinationDir, recursive: true); } catch { }
            }
            throw;
        }
    }

    private static string ReplaceUserIniNamespacePrefix(string userIniText, string oldPrefix, string newPrefix)
    {
        var oldLower = oldPrefix.ToLowerInvariant();
        var newLower = newPrefix.ToLowerInvariant();
        var lines = userIniText.Split('\n');
        var changed = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i];
            var hasCr = rawLine.EndsWith('\r');
            var line = hasCr ? rawLine[..^1] : rawLine;
            var trimmedStart = line.TrimStart();
            if (trimmedStart.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var indentLen = line.Length - trimmedStart.Length;
                lines[i] = line[..indentLen] + newLower + trimmedStart[oldLower.Length..] + (hasCr ? "\r" : string.Empty);
                changed = true;
            }
        }

        return changed ? string.Join('\n', lines) : userIniText;
    }

    private static readonly Regex SharedQuadUncoveredSkipSectionRegex = new(
        @"(?:\r?\n)*^\[[ \t]*TextureOverride_[^\]\r\n]*_UncoveredSkip[ \t]*\][ \t]*\r?\n(?<body>.*?)(?=^\[|\z)",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Removes stale v1.8.0 auto-emitted [TextureOverride_*_UncoveredSkip] sections targeting Unity's
    /// shared global post-process quad IB (e.g. a354e7dd, index_count <= 6), which otherwise freeze
    /// Bloom/post-process render targets and cause cross-character UI ghosting.
    /// </summary>
    public static bool SanitizeSharedQuadUncoveredSkipInIni(string iniPath)
    {
        if (string.IsNullOrWhiteSpace(iniPath) || !File.Exists(iniPath))
        {
            return false;
        }

        try
        {
            var rawBytes = File.ReadAllBytes(iniPath);
            var text = D3dxIniParser.DecodeUtf8(rawBytes);
            if (!text.Contains("UncoveredSkip", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var removed = false;
            var cleaned = SharedQuadUncoveredSkipSectionRegex.Replace(text, m =>
            {
                var body = m.Groups["body"].Value;
                var hashMatch = Regex.Match(body, @"^[ \t]*hash\s*=\s*([0-9a-fA-F]{8,16})\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (!hashMatch.Success || !CharacterProfileService.IsSharedPostProcessQuadIbHash(hashMatch.Groups[1].Value))
                {
                    return m.Value;
                }

                var hasSkip = Regex.IsMatch(body, @"^[ \t]*handling\s*=\s*skip\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                var countMatch = Regex.Match(body, @"^[ \t]*match_index_count\s*=\s*(\d+)\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                var hasDrawOrRun = Regex.IsMatch(body, @"^[ \t]*(?:drawindexed|draw|run)\s*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (!hasSkip || hasDrawOrRun)
                {
                    return m.Value;
                }
                if (countMatch.Success && int.TryParse(countMatch.Groups[1].Value, out var cnt) && cnt > 6)
                {
                    return m.Value;
                }

                removed = true;
                return "\r\n";
            });

            if (!removed)
            {
                return false;
            }

            var updatedBytes = EncodeSameBom(rawBytes, cleaned);
            AtomicReplaceFile(iniPath, updatedBytes);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static InstalledModShaderMigrationResult MigrateInstalledModsGlobalShaderHashes(
        string gameDirectory,
        GlobalShaderCatalogService? catalogService = null,
        CharacterProfileService? profileService = null,
        string? customModsDirectory = null,
        bool dryRun = false,
        bool mountInD3dxIni = true)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            return new InstalledModShaderMigrationResult(
                false,
                false,
                0,
                0,
                0,
                0,
                "未配置有效的游戏目录。",
                []);
        }

        var fullGame = Path.GetFullPath(gameDirectory.Trim());
        var effectiveCatalogSvc = catalogService ?? GlobalShaderCatalogService.Default;
        var catalog = effectiveCatalogSvc.LoadEffectiveCatalog(bypassCache: true);
        IReadOnlyList<CharacterProfile>? profiles = null;
        if (profileService is not null)
        {
            try
            {
                profiles = profileService.LoadAllProfiles();
            }
            catch
            {
                // Best-effort profile PS union.
            }
        }

        var globalPsCount = GlobalShaderCatalogService.BuildGlobalPixelShaderFilters(catalog, profiles, out _).Count;
        var coreUpdated = EnsureSharedCoreFiles(fullGame, effectiveCatalogSvc, profileService, dryRun);
        if (mountInD3dxIni)
        {
            var d3dxIniPath = Path.Combine(fullGame, "d3dx.ini");
            if (File.Exists(d3dxIniPath))
            {
                try
                {
                    var prevIni = File.ReadAllBytes(d3dxIniPath);
                    var nextIni = D3dxIniParser.ChangeIncludeBytes(prevIni, CoreIniRelativePath, enabled: true);
                    if (!nextIni.AsSpan().SequenceEqual(prevIni))
                    {
                        coreUpdated = true;
                        if (!dryRun)
                        {
                            AtomicReplaceFile(d3dxIniPath, nextIni);
                        }
                    }
                }
                catch
                {
                    if (!dryRun)
                    {
                        throw;
                    }
                }
            }
        }

        var legacyToCurrentCs = GlobalShaderCatalogService.BuildLegacyToCurrentCsMap(catalog);

        var modsRoot = ResolveModsRoot(fullGame, customModsDirectory);
        var updatedMods = new List<InstalledModCsHashMigrationItem>();
        var scannedModCount = 0;
        var totalReplacements = 0;

        if (Directory.Exists(modsRoot))
        {
            foreach (var modDir in Directory.EnumerateDirectories(modsRoot)
                         .OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var modId = Path.GetFileName(modDir);
                if (string.IsNullOrWhiteSpace(modId)
                    || modId.StartsWith(".", StringComparison.Ordinal)
                    || modId.Equals("disabled", StringComparison.OrdinalIgnoreCase)
                    || modId.Equals("backup", StringComparison.OrdinalIgnoreCase)
                    || modId.Equals("backups", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                scannedModCount++;
                if (legacyToCurrentCs.Count == 0)
                {
                    continue;
                }

                foreach (var iniPath in Directory.EnumerateFiles(modDir, "*.ini", SearchOption.AllDirectories)
                             .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    var relToMod = Path.GetRelativePath(modDir, iniPath);
                    var segs = relToMod.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
                    if (segs.Any(s => s.Equals("disabled", StringComparison.OrdinalIgnoreCase)
                                      || s.Equals("backup", StringComparison.OrdinalIgnoreCase)
                                      || s.Equals("backups", StringComparison.OrdinalIgnoreCase)
                                      || s.StartsWith(".", StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    var fileName = Path.GetFileName(iniPath);
                    if (fileName.Equals("pb_core.ini", StringComparison.OrdinalIgnoreCase)
                        || fileName.EndsWith(".bak.ini", StringComparison.OrdinalIgnoreCase)
                        || fileName.StartsWith("DISABLED", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var (replacedCount, replacements) = MigrateLegacyCsHashesInIni(iniPath, legacyToCurrentCs, dryRun);
                    if (replacedCount > 0)
                    {
                        totalReplacements += replacedCount;
                        updatedMods.Add(new InstalledModCsHashMigrationItem(modId, iniPath, replacedCount, replacements));
                    }
                }
            }
        }

        var parts = new List<string>();
        parts.Add(coreUpdated
            ? $"已刷新 pb_core.ini 全局 PS 过滤表（{globalPsCount} 条）"
            : $"pb_core.ini 全局 PS 过滤表已是最新（{globalPsCount} 条）");

        if (totalReplacements > 0)
        {
            parts.Add($"已迁移 {updatedMods.Count} 个已安装 Mod 的 {totalReplacements} 处历史蒙皮 cs_hash");
        }
        else if (legacyToCurrentCs.Count == 0)
        {
            parts.Add($"当前目录无待迁移的历史蒙皮 cs_hash（已扫描 {scannedModCount} 个 Mod）");
        }
        else
        {
            parts.Add($"已扫描 {scannedModCount} 个已安装 Mod，所有蒙皮 cs_hash 均为最新版本");
        }

        return new InstalledModShaderMigrationResult(
            Success: true,
            CoreIniUpdated: coreUpdated,
            GlobalPsFilterCount: globalPsCount,
            ScannedModCount: scannedModCount,
            UpdatedModCount: updatedMods.Count,
            TotalCsHashReplacements: totalReplacements,
            Message: string.Join("；", parts) + "。",
            UpdatedMods: updatedMods);
    }

    public InstalledModShaderMigrationResult MigrateInstalledModsGlobalShaderHashes(
        string gameDirectory,
        bool hotReload = true,
        GlobalShaderCatalogService? catalogService = null)
    {
        var game = ValidateGameDirectory(gameDirectory);
        return ExecuteWithLock(game, () =>
        {
            var res = MigrateInstalledModsGlobalShaderHashes(
                game,
                catalogService ?? GlobalShaderCatalogService.Default,
                _profileService,
                _installedModsDirectory);
            if (hotReload && (res.CoreIniUpdated || res.TotalCsHashReplacements > 0))
            {
                var reloadMsg = TryHotReloadAfterConfigChange(game);
                if (!string.IsNullOrWhiteSpace(reloadMsg))
                {
                    return res with { Message = $"{res.Message}{reloadMsg}" };
                }
            }
            return res;
        });
    }

    private static (int ReplacedCount, List<string> Replacements) MigrateLegacyCsHashesInIni(
        string iniPath,
        IReadOnlyDictionary<string, (string Category, string CurrentHash)> legacyToCurrentCs,
        bool dryRun = false)
    {
        byte[] originalBytes;
        try
        {
            originalBytes = File.ReadAllBytes(iniPath);
        }
        catch
        {
            return (0, []);
        }

        var text = D3dxIniParser.DecodeUtf8(originalBytes);
        if (!text.Contains("cs_hash", StringComparison.OrdinalIgnoreCase))
        {
            return (0, []);
        }

        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var hasTrailingNewline = text.EndsWith("\n", StringComparison.Ordinal);
        var normalized = text.Replace("\r\n", "\n");
        if (hasTrailingNewline)
        {
            normalized = normalized[..^1];
        }

        var lines = normalized.Split('\n');
        var replaced = 0;
        var summary = new List<string>();
        var seenPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < lines.Length; i++)
        {
            var m = PreSkinCsHashLineRegex.Match(lines[i]);
            if (!m.Success) continue;

            var oldHash = m.Groups["hash"].Value.ToLowerInvariant();
            if (!legacyToCurrentCs.TryGetValue(oldHash, out var target)) continue;
            if (oldHash.Equals(target.CurrentHash, StringComparison.OrdinalIgnoreCase)) continue;

            lines[i] = $"{m.Groups["prefix"].Value}{target.CurrentHash}{m.Groups["suffix"].Value}";
            replaced++;
            var pair = $"{target.Category}: {oldHash} -> {target.CurrentHash}";
            if (seenPairs.Add(pair))
            {
                summary.Add(pair);
            }
        }

        if (replaced == 0)
        {
            return (0, []);
        }

        if (!dryRun)
        {
            var rebuilt = string.Join(newline, lines) + (hasTrailingNewline ? newline : string.Empty);
            var updatedBytes = EncodeSameBom(originalBytes, rebuilt);
            if (!updatedBytes.AsSpan().SequenceEqual(originalBytes))
            {
                AtomicReplaceFile(iniPath, updatedBytes);
            }
        }
        return (replaced, summary);
    }

    public static int SanitizeInstalledModsSharedQuadSkips(string gameDirectory, string? customModsDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return 0;
        }

        var modsRoot = ResolveModsRoot(gameDirectory, customModsDirectory);
        if (!Directory.Exists(modsRoot))
        {
            return 0;
        }

        var fixedCount = 0;
        foreach (var modDir in Directory.EnumerateDirectories(modsRoot))
        {
            var entryIni = Path.Combine(modDir, "port_v2.ini");
            if (File.Exists(entryIni) && SanitizeSharedQuadUncoveredSkipInIni(entryIni))
            {
                fixedCount++;
            }
        }

        return fixedCount;
    }

    public ModOperationResult RepairV3Gates(string gameDirectory)
    {
        var game = ValidateGameDirectory(gameDirectory);
        return ExecuteWithLock(game, () =>
        {
            EnsureSharedCoreFiles(game);
            var sanitizedMods = SanitizeInstalledModsSharedQuadSkips(game, _installedModsDirectory);
            var mainPath = Path.Combine(game, "d3dx.ini");
            var previous = File.ReadAllBytes(mainPath);
            var text = D3dxIniParser.DecodeUtf8(previous);
            var fixedText = D3dxIniParser.EnsureV3Gates(text);
            var updated = EncodeSameBom(previous, fixedText);

            var d3dxChanged = !updated.AsSpan().SequenceEqual(previous);
            if (!d3dxChanged && sanitizedMods == 0)
            {
                return new ModOperationResult(true, "d3dx.ini 的 v3 门控与反斜杠配置均已符合规范，无需修复。");
            }

            if (d3dxChanged)
            {
                SaveD3dxConfig(game, previous, updated, allowLive: true);
            }
            var reloadMsg = TryHotReloadAfterConfigChange(game);
            var sanitizeNote = sanitizedMods > 0
                ? $"已自动清理 {sanitizedMods} 个已安装 Mod 中误屏蔽全局后处理 Quad (a354e7dd) 的 UncoveredSkip 段。"
                : string.Empty;
            var gateNote = d3dxChanged ? "已自动修复 v3 门控与 [Include] 反斜杠。" : string.Empty;
            return new ModOperationResult(true, $"{gateNote}{sanitizeNote}{reloadMsg}".Trim());
        });
    }

    public ModOperationResult SetCaptureMode(string gameDirectory, bool enable, bool keepMods = false)
    {
        var game = ValidateGameDirectory(gameDirectory);
        return ExecuteWithLock(game, () =>
        {
            var mainPath = Path.Combine(game, "d3dx.ini");
            var previous = File.ReadAllBytes(mainPath);
            var text = D3dxIniParser.DecodeUtf8(previous);
            var nextText = D3dxIniParser.SetCaptureMode(text, enable);
            var gameRunning = _launcher.GetRunningGamePids().Count > 0;
            var suspendedFile = GetCaptureSuspendedFilePath(game);

            if (enable)
            {
                var suspendedList = ReadSuspendedCaptureIncludes(game);

                if (!keepMods)
                {
                    var currentIncludes = D3dxIniParser.GetRawIncludePaths(nextText);
                    var seenKeys = suspendedList.Select(D3dxIniParser.NormalizeIncludeKey).ToHashSet(StringComparer.Ordinal);
                    foreach (var rawInc in currentIncludes)
                    {
                        if (IsSystemManagedInclude(rawInc))
                        {
                            continue;
                        }
                        var winInc = D3dxIniParser.ToWindowsIncludePath(rawInc);
                        var key = D3dxIniParser.NormalizeIncludeKey(winInc);
                        if (seenKeys.Add(key))
                        {
                            suspendedList.Add(winInc);
                        }
                        nextText = D3dxIniParser.ChangeInclude(nextText, winInc, enabled: false);
                    }

                    if (suspendedList.Count > 0)
                    {
                        WriteSuspendedCaptureIncludes(suspendedFile, suspendedList);
                    }
                }

                var updated = EncodeSameBom(previous, nextText);
                if (!updated.AsSpan().SequenceEqual(previous))
                {
                    SaveD3dxConfig(game, previous, updated, allowLive: true);
                }

                var suspendHint = keepMods
                    ? "（已按参数保留当前挂载的 Mod。）"
                    : suspendedList.Count > 0
                        ? $" 已自动安全暂挂 {suspendedList.Count} 个已启用 Mod（关闭抓帧模式后自动恢复）。"
                        : " 当前无已启用 Mod，已就绪纯净抓帧环境。";

                var restartHint = gameRunning
                    ? "该门控仅在启动时生效，请重启《绝区零》后再抓帧。"
                    : "下次启动《绝区零》即可安全进图抓帧。";

                return new ModOperationResult(
                    true,
                    $"已开启安全抓帧模式（descriptor_native_palette_views = 0，reserve_direct_draw_slots = 0，hunting = 2）。{suspendHint}{restartHint}");
            }
            else
            {
                var suspendedList = ReadSuspendedCaptureIncludes(game);
                var restoredCount = 0;
                var skippedConflicts = new List<string>();

                if (suspendedList.Count > 0)
                {
                    var allMods = ListMods(game);
                    var activeNowKeys = D3dxIniParser.GetActiveIncludeKeys(nextText);
                    var activeModsNow = allMods
                        .Where(m => activeNowKeys.Contains(D3dxIniParser.NormalizeIncludeKey(m.IncludePath)))
                        .ToList();

                    foreach (var savedInc in suspendedList)
                    {
                        var winInc = D3dxIniParser.ToWindowsIncludePath(savedInc);
                        var normKey = D3dxIniParser.NormalizeIncludeKey(winInc);
                        if (activeNowKeys.Contains(normKey))
                        {
                            continue;
                        }

                        var targetIniPath = D3dxIniParser.ResolveIncludePath(game, winInc);
                        if (!IsManagedOrGamePath(game, targetIniPath) || !File.Exists(targetIniPath))
                        {
                            continue;
                        }

                        var candidateMod = allMods.FirstOrDefault(m => D3dxIniParser.NormalizeIncludeKey(m.IncludePath) == normKey);
                        var conflictsWithNew = false;
                        if (candidateMod is not null && activeModsNow.Count > 0)
                        {
                            var activeAsEnabled = activeModsNow.Select(m => m with { Enabled = true }).ToList();
                            var conflicts = FindConflictingMods(game, candidateMod, activeAsEnabled);
                            if (conflicts.Count > 0)
                            {
                                conflictsWithNew = true;
                                skippedConflicts.Add($"{candidateMod.Name}（与新启用的 {conflicts[0].Name} 冲突）");
                            }
                        }

                        if (!conflictsWithNew)
                        {
                            nextText = D3dxIniParser.ChangeInclude(nextText, winInc, enabled: true);
                            activeNowKeys.Add(normKey);
                            if (candidateMod is not null)
                            {
                                activeModsNow.Add(candidateMod with { Enabled = true });
                            }
                            restoredCount++;
                        }
                    }

                    if (File.Exists(suspendedFile))
                    {
                        File.Delete(suspendedFile);
                    }
                }

                var updated = EncodeSameBom(previous, nextText);
                if (!updated.AsSpan().SequenceEqual(previous))
                {
                    SaveD3dxConfig(game, previous, updated, allowLive: true);
                }

                var archivedF9Count = QuarantineF9ShaderDumpResidue(game);
                var f9Hint = archivedF9Count > 0
                    ? $" 已自动归档 ShaderFixes 中 {archivedF9Count} 个 F9 导出的原版着色器残留。"
                    : string.Empty;
                var restoreHint = restoredCount > 0
                    ? $" 已自动恢复 {restoredCount} 个之前暂挂的 Mod。"
                    : string.Empty;
                var conflictHint = skippedConflicts.Count > 0
                    ? $" 以下旧 Mod 与新启用 Mod 冲突已保持禁用：{string.Join("、", skippedConflicts)}。"
                    : string.Empty;
                var restartHint = gameRunning
                    ? "请重启《绝区零》恢复满血 v3 性能模式。"
                    : "下次启动《绝区零》即以满血 v3 性能模式运行。";

                return new ModOperationResult(
                    true,
                    $"已关闭抓帧模式（descriptor_native_palette_views = 1，reserve_direct_draw_slots = 1）。{restoreHint}{f9Hint}{conflictHint}{restartHint}",
                    Warnings: skippedConflicts.Count > 0 ? skippedConflicts : null);
            }
        });
    }

    private static string GetCaptureSuspendedFilePath(string gameDirectory) =>
        Path.Combine(gameDirectory, StoreFolder, CaptureSuspendedFileName);

    private static List<string> ReadSuspendedCaptureIncludes(string gameDirectory)
    {
        try
        {
            var path = GetCaptureSuspendedFilePath(gameDirectory);
            if (File.Exists(path))
            {
                var doc = JsonSerializer.Deserialize<CaptureSuspendedRecord>(File.ReadAllText(path), JsonOptions);
                if (doc?.Includes is not null)
                {
                    return doc.Includes.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                }
            }
        }
        catch
        {
            // Ignore malformed suspended file.
        }
        return [];
    }

    private static void WriteSuspendedCaptureIncludes(string path, List<string> includes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var record = new CaptureSuspendedRecord
        {
            SuspendedAtUtc = DateTimeOffset.UtcNow,
            Includes = includes
        };
        AtomicReplaceFile(path, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record, JsonOptions)));
    }

    public ModOperationResult SetModKeysLocked(string gameDirectory, bool locked, bool applyLive = true)
    {
        var game = ValidateGameDirectory(gameDirectory);
        return ExecuteWithLock(game, () =>
        {
            var mainPath = Path.Combine(game, "d3dx.ini");
            var previous = File.ReadAllBytes(mainPath);
            var text = D3dxIniParser.DecodeUtf8(previous);
            var nextText = D3dxIniParser.SetModKeysLocked(text, locked);
            var updated = EncodeSameBom(previous, nextText);
            if (!updated.AsSpan().SequenceEqual(previous))
            {
                SaveD3dxConfig(game, previous, updated, allowLive: true);
            }

            var actionLabel = locked ? "已锁定所有 Mod 按键" : "已解锁 Mod 按键";
            if (!applyLive)
            {
                return new ModOperationResult(true, $"{actionLabel}（已写入 d3dx.ini）。");
            }

            var pids = _launcher.GetRunningGamePids();
            if (pids.Count == 0)
            {
                return new ModOperationResult(true, $"{actionLabel}（已写入 d3dx.ini，下次启动游戏生效）。");
            }

            if (pids.Count > 1)
            {
                return new ModOperationResult(true, $"{actionLabel}（已写入 d3dx.ini；检测到多个游戏进程，请在目标窗口按 F10 生效）。");
            }

            var exePath = Path.Combine(game, GameLauncherService.GameExeName);
            var live = _pipeClient.TrySetModKeysLocked(pids[0], exePath, locked);
            if (live.Applied)
            {
                return new ModOperationResult(
                    true,
                    locked
                        ? "已即时锁定所有 Mod 按键（免重载生效，当前已调好的外观不受影响，且不影响 F10 热重载）。"
                        : "已即时解锁 Mod 按键（免重载生效，可正常使用 Mod 快捷键）。");
            }

            if (live.UnsupportedByRuntime)
            {
                var reloadMsg = TryHotReloadAfterConfigChange(game);
                return new ModOperationResult(
                    true,
                    $"{actionLabel}（当前运行中的 d3d12.dll 尚不支持免重载锁定，已回退至热重载生效；升级新版运行时后可免重载即时锁定）。{reloadMsg}".Trim());
            }

            return new ModOperationResult(
                true,
                $"{actionLabel}（已写入 d3dx.ini；未能直连游戏管道：{live.Error}，可在游戏内按 F10 或重启生效）。");
        });
    }

    public ModOperationResult SetForegroundWindowGuard(string gameDirectory, bool enabled, bool triggerHotReload = true)
    {
        var game = ValidateGameDirectory(gameDirectory);
        return ExecuteWithLock(game, () =>
        {
            var mainPath = Path.Combine(game, "d3dx.ini");
            var previous = File.ReadAllBytes(mainPath);
            var text = D3dxIniParser.DecodeUtf8(previous);
            var nextText = D3dxIniParser.SetCheckForegroundWindow(text, enabled);
            var updated = EncodeSameBom(previous, nextText);
            if (!updated.AsSpan().SequenceEqual(previous))
            {
                SaveD3dxConfig(game, previous, updated, allowLive: true);
            }

            var reloadMsg = triggerHotReload ? TryHotReloadAfterConfigChange(game) : string.Empty;
            var label = enabled
                ? "已开启「仅游戏窗口在前台时响应按键」（切到浏览器/聊天框打字时不再触发 Mod 快捷键）。"
                : "已关闭「仅游戏窗口在前台时响应按键」（游戏在后台时也会响应快捷键）。";
            return new ModOperationResult(true, $"{label}{reloadMsg}".Trim());
        });
    }

    public ModOperationResult SetVerboseDx12Logging(string gameDirectory, bool enableDebug, bool triggerHotReload = true)
    {
        var game = ValidateGameDirectory(gameDirectory);
        return ExecuteWithLock(game, () =>
        {
            var mainPath = Path.Combine(game, "d3dx.ini");
            var previous = File.ReadAllBytes(mainPath);
            var text = D3dxIniParser.DecodeUtf8(previous);
            var nextText = D3dxIniParser.SetVerboseDebugLogging(text, enableDebug);
            var updated = EncodeSameBom(previous, nextText);
            if (!updated.AsSpan().SequenceEqual(previous))
            {
                SaveD3dxConfig(game, previous, updated, allowLive: true);
            }

            var reloadMsg = triggerHotReload ? TryHotReloadAfterConfigChange(game) : string.Empty;
            var label = enableDebug
                ? "已开启详细 DX12 排障日志（[Logging] log_level = debug）。复现并上传日志后建议关闭以恢复零开销模式。"
                : "已恢复轻量 DX12 诊断日志（[Logging] log_level = warning，仅记录启动与告警，整局 <10 KB、零帧率损耗）。";
            return new ModOperationResult(true, $"{label}{reloadMsg}".Trim());
        });
    }

    public ModOperationResult SetProbeSkipHashes(string gameDirectory, IReadOnlyList<string> ibHashes, bool triggerHotReload = true)
    {
        var game = ValidateGameDirectory(gameDirectory);
        var cleanHashes = ibHashes
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return ExecuteWithLock(game, () =>
        {
            var mainPath = Path.Combine(game, "d3dx.ini");
            var previous = File.ReadAllBytes(mainPath);
            var probeFullPath = Path.Combine(game, ProbeSkipRelativePath);

            byte[] updated;
            if (cleanHashes.Count == 0)
            {
                updated = D3dxIniParser.ChangeIncludeBytes(previous, ProbeSkipRelativePath, enabled: false);
                SaveD3dxConfig(game, previous, updated, allowLive: true);
                if (File.Exists(probeFullPath))
                {
                    File.Delete(probeFullPath);
                }

                var reloadHint = triggerHotReload ? TryHotReloadAfterConfigChange(game) : string.Empty;
                return new ModOperationResult(true, $"已恢复所有部位显示。{reloadHint}".Trim());
            }

            Directory.CreateDirectory(Path.GetDirectoryName(probeFullPath)!);
            var sb = new StringBuilder();
            sb.AppendLine("; Temporary Project Bunny Part-Skip Probe (Draw-level only, safe in capture mode)");
            sb.AppendLine();
            sb.AppendLine("[ShaderRegex_ProbeSkip_ArmPS]");
            sb.AppendLine("shader_model = ps_6_0");
            sb.AppendLine("CheckTextureOverride = ib");
            sb.AppendLine();
            sb.AppendLine("[ShaderRegex_ProbeSkip_ArmVS]");
            sb.AppendLine("shader_model = vs_6_0");
            sb.AppendLine("CheckTextureOverride = ib");
            sb.AppendLine();
            for (var i = 0; i < cleanHashes.Count; i++)
            {
                var h = cleanHashes[i];
                sb.AppendLine($"[TextureOverride_ProbeSkip_{i + 1}_{h}]");
                sb.AppendLine($"hash = {h}");
                sb.AppendLine("handling = skip");
                sb.AppendLine();
            }

            AtomicReplaceFile(probeFullPath, new UTF8Encoding(false).GetBytes(sb.ToString()));
            updated = D3dxIniParser.ChangeIncludeBytes(previous, ProbeSkipRelativePath, enabled: true);
            SaveD3dxConfig(game, previous, updated, allowLive: true);

            var reloadMsg = triggerHotReload ? TryHotReloadAfterConfigChange(game) : string.Empty;
            return new ModOperationResult(true, $"正在隐藏预览 {cleanHashes.Count} 个部位（{string.Join(", ", cleanHashes)}）。{reloadMsg}".Trim());
        });
    }

    public ModOperationResult TriggerHotReload(string gameDirectory)
    {
        var game = ValidateGameDirectory(gameDirectory);
        var archivedF9Count = QuarantineF9ShaderDumpResidue(game);
        var f9Hint = archivedF9Count > 0
            ? $"（已自动归档 ShaderFixes 中 {archivedF9Count} 个 F9 原版着色器残留）"
            : string.Empty;
        var pids = _launcher.GetRunningGamePids();
        if (pids.Count == 0)
        {
            return archivedF9Count > 0
                ? new ModOperationResult(true, $"已自动归档 ShaderFixes 中 {archivedF9Count} 个 F9 原版着色器残留；当前未检测到运行中的《绝区零》进程，下次启动即生效。")
                : new ModOperationResult(false, "未检测到运行中的《绝区零》进程。");
        }
        if (pids.Count > 1)
        {
            return new ModOperationResult(false, $"检测到多个《绝区零》进程，请在目标游戏窗口中按 F10。{f9Hint}");
        }

        try
        {
            _pipeClient.ReloadGame(pids[0], Path.Combine(game, GameLauncherService.GameExeName));
            return new ModOperationResult(true, $"热重载成功（PID: {pids[0]}）。{f9Hint}");
        }
        catch (Exception ex)
        {
            return new ModOperationResult(false, $"热重载失败：{ex.Message} 可在游戏内按 F10 手动重载。{f9Hint}");
        }
    }

    public SkinProbeResult CaptureSkinProbe(
        string gameDirectory,
        int frames = 2,
        int timeoutSeconds = 20,
        string? outputJsonPath = null)
    {
        var game = ValidateGameDirectory(gameDirectory);
        var pids = _launcher.GetRunningGamePids();
        if (pids.Count == 0)
        {
            return new SkinProbeResult(false, "not_running", 0, null, 0, 0, 0, 0, 0, false, null, null, "未检测到运行中的《绝区零》进程。");
        }
        if (pids.Count > 1)
        {
            return new SkinProbeResult(false, "ambiguous_pid", 0, null, 0, 0, 0, 0, 0, false, null, null, "检测到多个《绝区零》进程，请只保留一个目标进程后再探测。");
        }

        try
        {
            return _pipeClient.CaptureSkinProbe(
                pids[0],
                Path.Combine(game, GameLauncherService.GameExeName),
                frames,
                timeoutSeconds,
                outputJsonPath);
        }
        catch (Exception ex)
        {
            return new SkinProbeResult(false, "error", 0, pids[0], 0, 0, 0, 0, 0, false, null, null, $"免重启探针失败：{ex.Message}");
        }
    }

    public FrameCaptureResult CaptureFrame(string gameDirectory, bool metadataOnly = false, int timeoutSeconds = 35)
    {
        var game = ValidateGameDirectory(gameDirectory);
        var pids = _launcher.GetRunningGamePids();
        if (pids.Count == 0)
        {
            return new FrameCaptureResult(false, "not_running", null, null, metadataOnly, null, "未检测到运行中的《绝区零》进程。");
        }
        if (pids.Count > 1)
        {
            return new FrameCaptureResult(false, "ambiguous_pid", null, null, metadataOnly, null, "检测到多个《绝区零》进程，请只保留一个目标进程后再抓帧。");
        }

        try
        {
            return _pipeClient.CaptureFrame(pids[0], Path.Combine(game, GameLauncherService.GameExeName), metadataOnly, timeoutSeconds);
        }
        catch (Exception ex)
        {
            return new FrameCaptureResult(false, "error", null, null, metadataOnly, pids[0], $"抓帧失败：{ex.Message}");
        }
    }

    private ModOperationResult SetModEnabledCore(string game, string modId, bool enabling, bool autoDisableConflicts = true)
    {
        var allMods = ListMods(game);
        var mod = allMods.FirstOrDefault(m => m.Id == modId)
            ?? throw new InvalidOperationException("列表里的 Mod 已变化，请刷新后重试。");

        var mainPath = Path.Combine(game, "d3dx.ini");
        var previous = File.ReadAllBytes(mainPath);
        var updated = previous;
        var disabledConflicts = new List<string>();
        var warnings = new List<string>();

        if (enabling)
        {
            TryAutoGuardDistinctSkinPureTexConflicts(game, mod, allMods);
            var conflicts = FindConflictingMods(game, mod, allMods);
            if (autoDisableConflicts)
            {
                foreach (var conflict in conflicts)
                {
                    updated = D3dxIniParser.ChangeIncludeBytes(updated, conflict.IncludePath, enabled: false);
                    disabledConflicts.Add($"{conflict.Name} ({conflict.IncludePath})");
                }
            }
            else if (conflicts.Count > 0)
            {
                warnings.Add($"检测到与已启用配置存在潜在冲突（已按设置保留同时启用）：{string.Join("、", conflicts.Select(c => c.Name))}。");
            }
        }

        if (enabling)
        {
            EnsureSharedCoreFiles(game);
            if (!string.IsNullOrWhiteSpace(mod.IncludePath))
            {
                var fullModIni = D3dxIniParser.ResolveIncludePath(game, mod.IncludePath);
                if (IsManagedOrGamePath(game, fullModIni))
                {
                    SanitizeSharedQuadUncoveredSkipInIni(fullModIni);
                }
            }
            updated = D3dxIniParser.ChangeIncludeBytes(updated, CoreIniRelativePath, enabled: true);
        }

        updated = D3dxIniParser.ChangeIncludeBytes(updated, mod.IncludePath, enabling);
        SaveD3dxConfig(game, previous, updated, allowLive: true);

        var state = enabling ? "启用" : "禁用";
        var conflictHint = disabledConflicts.Count > 0
            ? $" 已自动停用冲突配置：{string.Join("、", disabledConflicts)}。"
            : string.Empty;

        if (enabling)
        {
            var mainText = D3dxIniParser.DecodeUtf8(updated);
            if (!D3dxIniParser.HasNativePaletteGate(mainText) && mod.IsV3PreSkin)
            {
                warnings.Add("当前处于抓帧模式（NativePaletteViews = 0），v3 Mod 仅适合临时单开预览；正式体验与光追验收请先关闭抓帧模式并重启游戏。");
            }
        }

        var warningHint = warnings.Count > 0 ? " 注意：" + string.Join(" ", warnings) : string.Empty;
        var pids = _launcher.GetRunningGamePids();
        if (pids.Count == 0)
        {
            return new ModOperationResult(true, $"已{state}：{mod.Name}。{conflictHint}{warningHint}", disabledConflicts, warnings);
        }

        if (pids.Count != 1)
        {
            return new ModOperationResult(
                true,
                $"已保存{state}设置：{mod.Name}。检测到多个游戏进程，请在目标游戏中按 F10。{conflictHint}{warningHint}",
                disabledConflicts,
                warnings);
        }

        try
        {
            _pipeClient.ReloadGame(pids[0], Path.Combine(game, GameLauncherService.GameExeName));
            return new ModOperationResult(true, $"已{state}并热重载：{mod.Name}。{conflictHint}{warningHint}", disabledConflicts, warnings);
        }
        catch (Exception ex)
        {
            return new ModOperationResult(
                true,
                $"已保存{state}设置：{mod.Name}。{ex.Message} 可在游戏内按 F10 应用。{conflictHint}{warningHint}",
                disabledConflicts,
                warnings);
        }
    }

    private string TryHotReloadAfterConfigChange(string game)
    {
        var pids = _launcher.GetRunningGamePids();
        if (pids.Count != 1)
        {
            return string.Empty;
        }

        try
        {
            _pipeClient.ReloadGame(pids[0], Path.Combine(game, GameLauncherService.GameExeName));
            return "已自动热重载游戏。";
        }
        catch (Exception ex)
        {
            return $"{ex.Message} 可在游戏内按 F10 生效。";
        }
    }

    private void SaveD3dxConfig(string game, byte[] previous, byte[] updated, bool allowLive)
    {
        if (updated.AsSpan().SequenceEqual(previous))
        {
            return;
        }

        if (!allowLive && _launcher.GetRunningGamePids().Count > 0)
        {
            throw new InvalidOperationException("请先完全退出《绝区零》，再执行此操作。");
        }

        var mainPath = Path.Combine(game, "d3dx.ini");
        if (!File.ReadAllBytes(mainPath).AsSpan().SequenceEqual(previous))
        {
            throw new InvalidOperationException("d3dx.ini 在操作期间发生了变化，请刷新后重试。");
        }

        var backupDir = Path.Combine(game, StoreFolder, "original");
        Directory.CreateDirectory(backupDir);
        var backupFile = Path.Combine(backupDir, "d3dx.ini");
        if (!File.Exists(backupFile))
        {
            AtomicReplaceFile(backupFile, previous);
        }

        AtomicReplaceFile(mainPath, updated);
    }

    private T ExecuteWithLock<T>(string game, Func<T> action)
    {
        var store = Path.Combine(game, StoreFolder);
        Directory.CreateDirectory(store);
        var lockPath = Path.Combine(store, "manager.lock");
        using var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        return action();
    }

    private static InspectedPackage InspectPackage(Dictionary<string, PackageAssetEntry> members, string fallbackLabel)
    {
        var manifests = members.Keys
            .Where(p => GetPosixFileName(p).Equals(PackageManifestName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (manifests.Count > 1)
        {
            throw new InvalidOperationException("一个压缩包只能包含一个 DX12 安装包清单。");
        }

        string id;
        string title;
        string character = string.Empty;
        string? category = null;
        string? sourceUrl = null;
        string? notes = null;
        string rootPrefix;
        string entryRelPosix;
        string sourceConfigPosix;

        if (manifests.Count == 1)
        {
            var manifestPath = manifests[0];
            var manifestText = D3dxIniParser.DecodeUtf8(members[manifestPath].ReadBytes());
            var manifest = JsonSerializer.Deserialize<PackageManifest>(manifestText, JsonOptions);
            if (manifest is null || !string.Equals(manifest.Format, FormatId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("安装包没有声明 Project Bunny DX12 格式。");
            }

            if (string.IsNullOrWhiteSpace(manifest.Id)
                || string.IsNullOrWhiteSpace(manifest.Name)
                || string.IsNullOrWhiteSpace(manifest.Entry)
                || !ModIdRegex.IsMatch(manifest.Id)
                || manifest.Name.Any(c => c < 32))
            {
                throw new InvalidOperationException("DX12 安装包清单需要有效的 id、name 和 entry。");
            }

            character = manifest.Character ?? string.Empty;
            if (character.Length > 60 || character.Any(c => c < 32))
            {
                throw new InvalidOperationException("DX12 安装包的 character 应为最多 60 个字符的角色名称。");
            }

            id = manifest.Id;
            title = manifest.Name.Trim();
            category = string.IsNullOrWhiteSpace(manifest.Category) ? null : manifest.Category.Trim();
            sourceUrl = string.IsNullOrWhiteSpace(manifest.SourceUrl) ? null : manifest.SourceUrl.Trim();
            notes = string.IsNullOrWhiteSpace(manifest.Notes) ? null : manifest.Notes.Trim();
            rootPrefix = GetPosixParent(manifestPath);
            entryRelPosix = D3dxIniParser.ValidateMemberPath(manifest.Entry);
            sourceConfigPosix = CombinePosix(rootPrefix, entryRelPosix);
        }
        else
        {
            var candidates = members
                .Where(kv =>
                {
                    var fileName = GetPosixFileName(kv.Key);
                    if (!fileName.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)) return false;
                    if (fileName.Equals("d3dx.ini", StringComparison.OrdinalIgnoreCase)
                        || fileName.Equals("d3dx_user.ini", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                    var content = D3dxIniParser.DecodeUtf8(kv.Value.ReadBytes());
                    return D3dxIniParser.HasDx12Marker(content);
                })
                .Select(kv => kv.Key)
                .ToList();

            var conventional = candidates.Where(p => GetPosixFileName(p).Equals("port_v2.ini", StringComparison.OrdinalIgnoreCase)).ToList();
            if (conventional.Count == 0)
            {
                conventional = candidates.Where(p => GetPosixFileName(p).Equals(LegacyIni, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            if (conventional.Count == 1)
            {
                candidates = conventional;
            }

            if (candidates.Count != 1)
            {
                throw new InvalidOperationException("请选择 DX12 Mod 安装包（支持 .zip / .7z / .rar）。原版 DX11 包或只含转换脚本的包无法直接安装。");
            }

            sourceConfigPosix = candidates[0];
            rootPrefix = GetPosixParent(sourceConfigPosix);
            entryRelPosix = GetPosixFileName(sourceConfigPosix);
            id = "mod-" + ComputeSha256Hex(members[sourceConfigPosix].ReadBytes())[..20];
            title = fallbackLabel.Trim();
        }

        if (!members.ContainsKey(sourceConfigPosix) || !entryRelPosix.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"压缩包找不到入口 INI：{entryRelPosix}");
        }

        var allowed = new Dictionary<string, PackageAssetEntry>(StringComparer.Ordinal);
        foreach (var (posixPath, entry) in members)
        {
            if (!TryGetRelativePosix(rootPrefix, posixPath, out var relative))
            {
                continue;
            }

            var ext = Path.GetExtension(relative);
            var fileName = GetPosixFileName(relative);
            if (!AllowedAssetExtensions.Contains(ext))
            {
                continue;
            }

            if (fileName.Equals(PackageManifestName, StringComparison.OrdinalIgnoreCase)
                || fileName.Equals(InstallRecordName, StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("d3dx.ini", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("d3dx_user.ini", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            allowed[relative] = entry;
        }

        if (!allowed.ContainsKey(entryRelPosix))
        {
            throw new InvalidOperationException("入口必须是 Mod 配置，不能是 Project Bunny 主配置。");
        }

        var allowedNamesLower = allowed.Keys.Select(k => k.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        foreach (var (relPath, entry) in allowed)
        {
            if (!relPath.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var iniText = D3dxIniParser.DecodeUtf8(entry.ReadBytes());
            var relDir = GetPosixParent(relPath);
            foreach (var (command, value) in D3dxIniParser.ExtractFileReferences(iniText))
            {
                if (command.EndsWith("s", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(Path.GetExtension(value)))
                {
                    continue;
                }

                var validatedVal = D3dxIniParser.ValidateMemberPath(value);
                var target = CombinePosix(relDir, validatedVal).ToLowerInvariant();
                var present = command.Equals("include_recursive", StringComparison.OrdinalIgnoreCase)
                    ? allowedNamesLower.Any(item => item.StartsWith(target + "/", StringComparison.Ordinal) && item.EndsWith(".ini", StringComparison.Ordinal))
                    : allowedNamesLower.Contains(target);

                if (!present)
                {
                    throw new InvalidOperationException($"安装包缺少 {relPath} 引用的文件或目录：{value}");
                }
            }
        }

        return new InspectedPackage(id, title, character.Trim(), entryRelPosix, allowed, sourceUrl, notes, category);
    }

    private Dictionary<string, CatalogEntry> LoadCharacterCatalog()
    {
        try
        {
            if (File.Exists(_catalogPath))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, CatalogEntry>>(
                    File.ReadAllText(_catalogPath),
                    JsonOptions);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
        }
        catch
        {
            // Ignore malformed catalog.
        }
        return new Dictionary<string, CatalogEntry>(StringComparer.OrdinalIgnoreCase);
    }

    private static string GetCharacterOverrideFile(string gameDirectory)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        // Match Python's os.path.normcase(str(game.resolve())) on Windows (lowercase + backslashes).
        var normCase = Path.GetFullPath(gameDirectory).TrimEnd('\\').ToLowerInvariant();
        var key = ComputeSha256Hex(Encoding.UTF8.GetBytes(normCase))[..24];
        return Path.Combine(localAppData, StoreFolder, $"{key}-characters.json");
    }

    private static Dictionary<string, string> LoadCharacterOverrides(string gameDirectory)
    {
        try
        {
            var path = GetCharacterOverrideFile(gameDirectory);
            if (File.Exists(path))
            {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path), JsonOptions)
                    ?? new Dictionary<string, string>(StringComparer.Ordinal);
            }
        }
        catch
        {
            // Ignore malformed overrides file.
        }
        return new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private static string GetCharacterOverrideKey(string identifier, string entryHash)
    {
        if (identifier == LegacyIni || identifier.StartsWith(ManualPrefix, StringComparison.Ordinal))
        {
            return $"{identifier}:{entryHash}";
        }
        return identifier;
    }

    private static string? FindPreviewImage(string directory)
    {
        foreach (var name in PreviewFileNames)
        {
            var full = Path.Combine(directory, name);
            if (File.Exists(full))
            {
                return full;
            }
        }
        // Fallback: any image in root of mod directory.
        try
        {
            return Directory.EnumerateFiles(directory, "*.*", SearchOption.TopDirectoryOnly)
                .FirstOrDefault(f =>
                {
                    var ext = Path.GetExtension(f);
                    return ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".png", StringComparison.OrdinalIgnoreCase);
                });
        }
        catch
        {
            return null;
        }
    }

    private static byte[] ReadZipEntryBytes(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static byte[] EncodeSameBom(byte[] original, string text)
    {
        var hasBom = original.Length >= 3 && original[0] == 0xEF && original[1] == 0xBB && original[2] == 0xBF;
        var body = Encoding.UTF8.GetBytes(text);
        if (!hasBom) return body;
        var res = new byte[3 + body.Length];
        res[0] = 0xEF;
        res[1] = 0xBB;
        res[2] = 0xBF;
        Buffer.BlockCopy(body, 0, res, 3, body.Length);
        return res;
    }

    private static void AtomicReplaceFile(string path, byte[] data)
    {
        var dir = Path.GetDirectoryName(path) ?? ".";
        var temp = Path.Combine(dir, $"dx12-manager-{Guid.NewGuid():N}.tmp");
        File.WriteAllBytes(temp, data);
        try
        {
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private static bool IsPathInside(string rootDir, string candidatePath)
    {
        var root = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(candidatePath);
        return candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static string ComputeSha256Hex(byte[] data)
    {
        return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    }

    private static string GetPosixParent(string posixPath)
    {
        var idx = posixPath.LastIndexOf('/');
        return idx < 0 ? string.Empty : posixPath[..idx];
    }

    private static string GetPosixFileName(string posixPath)
    {
        var idx = posixPath.LastIndexOf('/');
        return idx < 0 ? posixPath : posixPath[(idx + 1)..];
    }

    private static string CombinePosix(string parent, string child)
    {
        return string.IsNullOrEmpty(parent) ? child : $"{parent}/{child}";
    }

    private static bool TryGetRelativePosix(string rootPrefix, string fullPosix, out string relative)
    {
        if (string.IsNullOrEmpty(rootPrefix))
        {
            relative = fullPosix;
            return true;
        }

        var prefix = rootPrefix + "/";
        if (fullPosix.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            relative = fullPosix[prefix.Length..];
            return true;
        }

        relative = string.Empty;
        return false;
    }

    private sealed record PackageAssetEntry(Func<byte[]> ReadBytes, Action<string> WriteToFile);

    private sealed class PackageArchiveSession : IDisposable
    {
        private readonly ZipArchive? _zipArchive;
        private readonly string? _tempExtractDir;

        public Dictionary<string, PackageAssetEntry> Members { get; }

        private PackageArchiveSession(
            Dictionary<string, PackageAssetEntry> members,
            ZipArchive? zipArchive,
            string? tempExtractDir)
        {
            Members = members;
            _zipArchive = zipArchive;
            _tempExtractDir = tempExtractDir;
        }

        public static PackageArchiveSession Open(string archivePath, string tempParentDir)
        {
            var members = new Dictionary<string, PackageAssetEntry>(StringComparer.Ordinal);
            var folded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ext = Path.GetExtension(archivePath);

            if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                var archive = ZipFile.OpenRead(archivePath);
                try
                {
                    foreach (var entry in archive.Entries)
                    {
                        // Check POSIX symlink bit in external attributes (0120000 << 16).
                        var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
                        if (unixMode == 0xA000)
                        {
                            throw new InvalidOperationException("DX12 安装包不能包含符号链接。");
                        }

                        if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                        {
                            continue;
                        }

                        var validated = D3dxIniParser.ValidateMemberPath(entry.FullName);
                        if (!folded.Add(validated))
                        {
                            throw new InvalidOperationException($"压缩包里有重复路径：{validated}");
                        }

                        var captured = entry;
                        members[validated] = new PackageAssetEntry(
                            () => ReadZipEntryBytes(captured),
                            destPath =>
                            {
                                using var reader = captured.Open();
                                using var writer = File.Create(destPath);
                                reader.CopyTo(writer);
                            });
                    }

                    return new PackageArchiveSession(members, archive, null);
                }
                catch
                {
                    archive.Dispose();
                    throw;
                }
            }

            var extractRoot = Path.Combine(tempParentDir, ".extract-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(extractRoot);
            try
            {
                using var archive = ArchiveFactory.OpenArchive(archivePath);

                void RegisterExtracted(string rawKey, Action<string> writeAction)
                {
                    var validated = D3dxIniParser.ValidateMemberPath(rawKey);
                    if (!folded.Add(validated))
                    {
                        throw new InvalidOperationException($"压缩包里有重复路径：{validated}");
                    }

                    var diskPath = Path.Combine(extractRoot, validated.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(diskPath)!);
                    writeAction(diskPath);
                    members[validated] = new PackageAssetEntry(
                        () => File.ReadAllBytes(diskPath),
                        destPath => File.Copy(diskPath, destPath, overwrite: true));
                }

                if (archive.IsSolid || archive.Type == SharpCompress.Common.ArchiveType.SevenZip)
                {
                    using var reader = archive.ExtractAllEntries();
                    while (reader.MoveToNextEntry())
                    {
                        var entry = reader.Entry;
                        if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key)) continue;
                        if (!string.IsNullOrWhiteSpace(entry.LinkTarget))
                        {
                            throw new InvalidOperationException("DX12 安装包不能包含符号链接。");
                        }

                        RegisterExtracted(entry.Key, diskPath =>
                        {
                            using var fs = File.Create(diskPath);
                            reader.WriteEntryTo(fs);
                        });
                    }
                }
                else
                {
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key)) continue;
                        if (!string.IsNullOrWhiteSpace(entry.LinkTarget))
                        {
                            throw new InvalidOperationException("DX12 安装包不能包含符号链接。");
                        }

                        RegisterExtracted(entry.Key, diskPath =>
                        {
                            using var src = entry.OpenEntryStream();
                            using var fs = File.Create(diskPath);
                            src.CopyTo(fs);
                        });
                    }
                }

                return new PackageArchiveSession(members, null, extractRoot);
            }
            catch
            {
                try { if (Directory.Exists(extractRoot)) Directory.Delete(extractRoot, recursive: true); } catch { }
                throw;
            }
        }

        public void Dispose()
        {
            _zipArchive?.Dispose();
            if (!string.IsNullOrWhiteSpace(_tempExtractDir) && Directory.Exists(_tempExtractDir))
            {
                try { Directory.Delete(_tempExtractDir, recursive: true); } catch { }
            }
        }
    }

    private sealed record InspectedPackage(
        string Id,
        string Name,
        string Character,
        string EntryRelativePosix,
        Dictionary<string, PackageAssetEntry> Assets,
        string? SourceUrl,
        string? Notes,
        string? Category = null);

    private sealed class PackageManifest
    {
        public string? Format { get; set; }
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Entry { get; set; }
        public string? Character { get; set; }
        public string? Category { get; set; }
        public string? SourceUrl { get; set; }
        public string? Notes { get; set; }
    }

    internal static string DetectModCategory(
        string? explicitCategory,
        string? rawCharacter,
        string iniText,
        string? modDir,
        bool hasKnownCharacter)
    {
        if (string.Equals(explicitCategory?.Trim(), "Utility", StringComparison.OrdinalIgnoreCase))
        {
            return "Utility";
        }

        if (!string.IsNullOrWhiteSpace(iniText)
            && iniText.Contains("Converter V4 UI / 2D Texture Pack", StringComparison.OrdinalIgnoreCase))
        {
            return "Utility";
        }

        if (!string.IsNullOrWhiteSpace(rawCharacter))
        {
            var c = rawCharacter.Trim();
            if (c.Contains("通用", StringComparison.OrdinalIgnoreCase)
                || c.Contains("全局", StringComparison.OrdinalIgnoreCase)
                || c.Equals("Utility", StringComparison.OrdinalIgnoreCase)
                || c.Equals("Global", StringComparison.OrdinalIgnoreCase)
                || c.Equals("General", StringComparison.OrdinalIgnoreCase))
            {
                return "Utility";
            }
        }

        if (hasKnownCharacter)
        {
            return "Character";
        }

        var hasPortMeshes = !string.IsNullOrWhiteSpace(modDir)
            && Directory.Exists(Path.Combine(modDir, "PortMeshes"));
        if (!hasPortMeshes && !string.IsNullOrWhiteSpace(iniText))
        {
            var hasShaderRule = iniText.Contains("[ShaderRegex", StringComparison.OrdinalIgnoreCase)
                || iniText.Contains("[ShaderOverride", StringComparison.OrdinalIgnoreCase);
            var hasTextureOverride = iniText.Contains("[TextureOverride", StringComparison.OrdinalIgnoreCase);
            if (hasShaderRule && !hasTextureOverride)
            {
                return "Utility";
            }
        }

        return "Character";
    }

    private sealed class InstallRecord
    {
        public string? Name { get; set; }
        public string? Entry { get; set; }
        public string? EntryHash { get; set; }
        public string? Character { get; set; }
        public string? Category { get; set; }
        public string? SourceUrl { get; set; }
        public string? Notes { get; set; }
    }

    private sealed class CatalogEntry
    {
        public string? Name { get; set; }
        public string? Character { get; set; }
    }

    private sealed class CaptureSuspendedRecord
    {
        public DateTimeOffset SuspendedAtUtc { get; set; }
        public List<string> Includes { get; set; } = [];
    }
}
