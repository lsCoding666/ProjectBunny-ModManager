using System.Text.RegularExpressions;

namespace ProjectBunny.Core.Services.Converter;

internal enum ExternalLibraryDisposition
{
    /// <summary>Natively translated to DX12 v3 core primitives (e.g. ZZMI\SetTextures -> PB\SetTextures, TTL -> PB\TTL).</summary>
    NativeTranslated,

    /// <summary>Safely dropped/absorbed without error or user-facing warning (e.g. BuiltInCommandList, CommandListSkinTexture).</summary>
    SafeDegraded,

    /// <summary>Safely stripped from emitted INI while surfacing an explicit preflight warning.</summary>
    StrippedWithWarning,
}

internal sealed record ExternalLibraryDescriptor(
    string LibraryId,
    string DisplayName,
    ExternalLibraryDisposition Disposition,
    Regex RunTargetPattern,
    Regex? StatementLinePattern,
    Regex? PreflightDetectPattern,
    string? PreflightWarningMessage);

/// <summary>
/// Unified registry for external DX11 / ZZMI / 3DMigoto library references encountered during DX11 -> DX12 conversion.
/// Centralizes classification, routing, safe stripping, and preflight warnings across Frontend, Matcher, and Emitter.
/// </summary>
internal static class ExternalLibraryAdapter
{
    private static readonly Regex ZzmiSetTexturesRunLineRegex = new(
        @"^([ \t]*(?:pre[ \t]+|post[ \t]+)?)run[ \t]*=[ \t]*CommandList\\(?:ZZMI|SlotFix)\\SetTextures\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RabbitFxResourceLineRegex = new(
        @"^Resource\\RabbitFX\\",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StrippedExternalShaderEqRegex = new(
        @"\b(?:ps|vs|cs|gs|hs|ds)[ \t]*==[ \t]*\$\\(?:RabbitFX|TexFx|z?Healthbar|TTL|SlotFix)\\[A-Za-z0-9_.-]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StrippedExternalShaderNeqRegex = new(
        @"\b(?:ps|vs|cs|gs|hs|ds)[ \t]*!=[ \t]*\$\\(?:RabbitFX|TexFx|z?Healthbar|TTL|SlotFix)\\[A-Za-z0-9_.-]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StrippedExternalVarExprRegex = new(
        @"(?:\$\\(?:RabbitFX|TexFx|z?Healthbar|TTL|SlotFix)\\[A-Za-z0-9_.-]+|@Resource\\(?:TTL|RabbitFX|TexFx)\\[A-Za-z0-9_.-]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IReadOnlyList<ExternalLibraryDescriptor> Registry { get; } =
    [
        new(
            LibraryId: "zzmi-slotfix",
            DisplayName: "ZZMI SlotFix",
            Disposition: ExternalLibraryDisposition.NativeTranslated,
            RunTargetPattern: new Regex(@"^CommandList\\(?:ZZMI|SlotFix)\\SetTextures\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            StatementLinePattern: new Regex(@"^(?:(?:pre|post)[ \t]+)?run[ \t]*=[ \t]*CommandList\\(?:ZZMI|SlotFix)\\SetTextures\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            PreflightDetectPattern: null,
            PreflightWarningMessage: null),

        new(
            LibraryId: "zzmi-slotfix-cleanup",
            DisplayName: "ZZMI SlotFix CleanUp",
            Disposition: ExternalLibraryDisposition.SafeDegraded,
            RunTargetPattern: new Regex(@"^CommandList\\(?:SlotFix|ZZMI)\\(?:CleanUp|Reset|Clear)[A-Za-z0-9_.-]*\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            StatementLinePattern: new Regex(@"^(?:(?:pre|post)[ \t]+)?run[ \t]*=[ \t]*CommandList\\(?:SlotFix|ZZMI)\\(?:CleanUp|Reset|Clear)[A-Za-z0-9_.-]*\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            PreflightDetectPattern: null,
            PreflightWarningMessage: null),

        new(
            LibraryId: "zzmi-ttlib",
            DisplayName: "ZZMI TTLib",
            Disposition: ExternalLibraryDisposition.NativeTranslated,
            RunTargetPattern: new Regex(@"^CommandList\\TTL\\", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            StatementLinePattern: null,
            PreflightDetectPattern: null,
            PreflightWarningMessage: null),

        new(
            LibraryId: "3dmigoto-builtin",
            DisplayName: "3DMigoto Built-in Helpers",
            Disposition: ExternalLibraryDisposition.SafeDegraded,
            RunTargetPattern: new Regex(@"^(?:BuiltInCommandList|CommandListSkinTexture\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            StatementLinePattern: new Regex(@"^(?:(?:pre|post)[ \t]+)?run[ \t]*=[ \t]*(?:BuiltInCommandList|CommandListSkinTexture\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            PreflightDetectPattern: null,
            PreflightWarningMessage: null),

        new(
            LibraryId: "3dmigoto-help-ini",
            DisplayName: "3DMigoto ShaderFixes help.ini Notifications",
            Disposition: ExternalLibraryDisposition.SafeDegraded,
            RunTargetPattern: new Regex(@"^CustomShader\\ShaderFixes\\help\.ini\\", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            StatementLinePattern: new Regex(@"^(?:(?:pre|post)[ \t]+)?(?:run[ \t]*=[ \t]*CustomShader\\ShaderFixes\\help\.ini\\|Resource\\ShaderFixes\\help\.ini\\|\$\\ShaderFixes\\help\.ini\\)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            PreflightDetectPattern: null,
            PreflightWarningMessage: null),

        new(
            LibraryId: "rabbitfx",
            DisplayName: "RabbitFX",
            Disposition: ExternalLibraryDisposition.StrippedWithWarning,
            RunTargetPattern: new Regex(@"^CommandList\\RabbitFX\\", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            StatementLinePattern: new Regex(@"^(?:(?:(?:pre|post)[ \t]+)?run[ \t]*=[ \t]*CommandList\\RabbitFX\\|\$\\RabbitFX\\)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            PreflightDetectPattern: new Regex(@"(?:CommandList\\RabbitFX\\|\$\\RabbitFX\\)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            PreflightWarningMessage: "[外部库转译 · RabbitFX] 检测到 DX11 RabbitFX 特效/发光调用；已自动转译 FXMap 透明镂空与 GlowMap 发光为 DX12 原生延迟合成管线。"),

        new(
            LibraryId: "texfx",
            DisplayName: "TexFx",
            Disposition: ExternalLibraryDisposition.StrippedWithWarning,
            RunTargetPattern: new Regex(@"^CommandList\\TexFx\\", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            StatementLinePattern: new Regex(@"^(?:(?:(?:pre|post)[ \t]+)?run[ \t]*=[ \t]*CommandList\\TexFx\\|\$\\TexFx\\|Resource\\TexFx\\)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            PreflightDetectPattern: new Regex(@"(?:CommandList\\TexFx\\|\$\\TexFx\\)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            PreflightWarningMessage: "[外部库降级 · TexFx] 检测到 DX11 TexFx 材质特效库调用；当前已安全剥离特效段，主模型与基础贴图正常渲染。"),

        new(
            LibraryId: "zzmi-legacy-shapekeys",
            DisplayName: "ZZMI Legacy Shapekeys Library",
            Disposition: ExternalLibraryDisposition.StrippedWithWarning,
            RunTargetPattern: new Regex(@"^(?:CommandList|CustomShader)?[\\.]?(?:ShapeKeyApply|ShapeKeyDataGather|ShapeKeySetValue)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            StatementLinePattern: new Regex(@"^(?:(?:pre|post)[ \t]+)?run[ \t]*=[ \t]*(?:CommandList|CustomShader)?[\\.]?(?:ShapeKeyApply|ShapeKeyDataGather|ShapeKeySetValue)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            PreflightDetectPattern: new Regex(@"\b(?:ShapeKeyApply|ShapeKeyDataGather|ShapeKeySetValue)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            PreflightWarningMessage: "[外部库降级 · 旧版 Shapekeys] 检测到已弃用的 ZZMI 外部 Shapekeys 库调用；已安全剥离并保留基础静态网格（独立 ShapeKey.hlsl 不受影响）。"),

        new(
            LibraryId: "zzmi-healthbar",
            DisplayName: "ZZMI HP bar (Healthbar)",
            Disposition: ExternalLibraryDisposition.StrippedWithWarning,
            RunTargetPattern: new Regex(@"^CommandList\\(?:z?Healthbar)\\", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            StatementLinePattern: new Regex(@"^(?:(?:(?:pre|post)[ \t]+)?run[ \t]*=[ \t]*CommandList\\(?:z?Healthbar)\\|\$\\(?:z?Healthbar)\\)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            PreflightDetectPattern: new Regex(@"(?:CommandList\\(?:z?Healthbar)\\|\$\\(?:z?Healthbar)\\)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            PreflightWarningMessage: "[外部库降级 · HP bar] 检测到 ZZMI 血条联动库（Healthbar）引用；当前 DX12 暂未接入血条读取，相关血量联动调用已安全剥离。"),
    ];

    /// <summary>
    /// Returns true when a <c>run = &lt;target&gt;</c> target belongs to a known external library handled by the converter,
    /// preventing the frontend from treating it as an undefined local section and cascading-stripping its caller CommandList.
    /// </summary>
    public static bool IsHandledExternalRunTarget(string runTarget)
    {
        if (string.IsNullOrWhiteSpace(runTarget))
        {
            return false;
        }

        var trimmed = runTarget.Trim();
        foreach (var entry in Registry)
        {
            if (entry.RunTargetPattern.IsMatch(trimmed))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Rewrites <c>run = CommandList\ZZMI\SetTextures</c> into the shared DX12 core dynamic texture router when enabled.
    /// Returns true if the line was a ZZMI SetTextures directive (even when dropped in legacy fallback mode).
    /// </summary>
    public static bool TryRewriteZzmiSetTexturesRun(
        string rawLine,
        bool useSharedCoreFallbackResources,
        out string? rewrittenLine)
    {
        var match = ZzmiSetTexturesRunLineRegex.Match(rawLine);
        if (!match.Success)
        {
            rewrittenLine = null;
            return false;
        }

        rewrittenLine = useSharedCoreFallbackResources
            ? $"{match.Groups[1].Value}run = {Dx12ModService.SharedSetTexturesCommandListName}"
            : null;
        return true;
    }

    /// <summary>
    /// Returns true when an INI statement line belongs to an external library call/variable that should be dropped
    /// during DX12 emission (preserving standard RabbitFX PBR texture slots when requested).
    /// </summary>
    public static bool ShouldDropExternalStatementLine(
        string trimmedLine,
        string rawLine,
        bool preserveStandardRabbitFxPbrSlots = true)
    {
        if (string.IsNullOrWhiteSpace(trimmedLine))
        {
            return false;
        }

        if (RabbitFxResourceLineRegex.IsMatch(trimmedLine))
        {
            return !preserveStandardRabbitFxPbrSlots || !Dx11IniSyntax.ZzmiSlotRegex.IsMatch(rawLine);
        }

        foreach (var entry in Registry)
        {
            if (entry.StatementLinePattern is not null && entry.StatementLinePattern.IsMatch(trimmedLine))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Neutralizes stripped external library cross-namespace variables (e.g. <c>$\RabbitFX\RabbitFXFilter</c>)
    /// appearing inside conditional or assignment expressions so they safely degrade without leaving unresolved
    /// cross-namespace references in DX12 v3 INI output.
    /// </summary>
    public static string NeutralizeStrippedExternalVarsInExpression(string rawLine)
    {
        if (string.IsNullOrEmpty(rawLine)
            || (!rawLine.Contains(@"$\", StringComparison.Ordinal)
                && !rawLine.Contains("@Resource\\", StringComparison.OrdinalIgnoreCase)))
        {
            return rawLine;
        }

        var result = StrippedExternalShaderEqRegex.Replace(rawLine, "0");
        result = StrippedExternalShaderNeqRegex.Replace(result, "1");
        result = StrippedExternalVarExprRegex.Replace(result, "0");
        return result;
    }

    /// <summary>
    /// Scans parsed DX11 INI documents and returns deduplicated preflight warnings for external libraries
    /// classified as <see cref="ExternalLibraryDisposition.StrippedWithWarning"/>.
    /// </summary>
    public static IReadOnlyList<string> CollectPreflightWarnings(IReadOnlyList<ParsedIniDoc> docs)
    {
        if (docs.Count == 0)
        {
            return [];
        }

        var warnings = new List<string>();
        foreach (var entry in Registry)
        {
            if (entry.Disposition != ExternalLibraryDisposition.StrippedWithWarning
                || entry.PreflightDetectPattern is null
                || string.IsNullOrWhiteSpace(entry.PreflightWarningMessage))
            {
                continue;
            }

            if (docs.Any(d => entry.PreflightDetectPattern.IsMatch(d.RawText)))
            {
                warnings.Add(entry.PreflightWarningMessage);
            }
        }

        return warnings;
    }
}
