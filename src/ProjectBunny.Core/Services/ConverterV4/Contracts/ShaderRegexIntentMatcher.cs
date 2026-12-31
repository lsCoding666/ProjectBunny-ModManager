using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.ConverterV4.Ast;

namespace ProjectBunny.Core.Services.ConverterV4.Contracts;

public enum ShaderRegexIntentKind
{
    NativeDrawChainArm = 0,
    AlphaCutoutDiscard,
    MatCapArrayOverride,
    BakedMrtSurfaceOverlay,
    AlbedoSurfaceBakeInjection,
    RimLightInlineInjection,
    MrtO2WInlineInjection,
    OutlineInlineInjection,
    CustomProceduralInjection
}

public sealed record ShaderRegexMaskSlotInfo(
    int SlotNumber,
    int SampleChannel,             // 0=R, 1=G, 2=B, 3=A
    int OpacityInvert = 1,         // 1 = high channel value is opaque (`lt`+`discard_nz` / `ge`+`discard_z`); 0 = high channel value is transparent (`ge/gt`+`discard_nz`)
    bool IsSplitSheerMask = false, // true when one branch uses `discard_z` and the else branch uses `discard_nz` on this sampled channel
    double? ThresholdLiteral = null);

public sealed record MatchedShaderRegexIntent(
    string BaseSectionName,
    string SourceIniPath,
    ShaderRegexIntentKind Kind,
    string Summary,
    string? ShaderModel,
    string? FilterIndexLiteral,
    IReadOnlyList<int> DeclaredHighSrvSlots,
    IReadOnlyList<ShaderRegexMaskSlotInfo> CutoutMaskSlots,
    int? MatCapHighSlot,
    int? TargetNativeMatCapSlot,
    int? SplitParamBufferSlot = null,
    int SplitParamAlphaComponent = 2,
    int? MatCapOverrideCbvRow = null,
    float? MatCapOverrideSlice = null,
    string? PatternText = null,
    string? InsertDeclarationsText = null,
    string? ReplaceText = null,
    IReadOnlyList<string>? TempNames = null,
    string? AlbedoCaptureName = null,
    string? NormalCaptureName = null,
    string? ViewCaptureName = null,
    string? AlbedoWriteSwizzle = null,
    IReadOnlyList<int>? ReferencedIniParamSlots = null,
    string? LightCaptureName = null,
    string? ShadeCaptureName = null,
    string? ShadeCaptureSwizzle = null,
    string? PaintCaptureName = null,
    IReadOnlyList<string>? PaintChannelCaptureNames = null,
    string? PrimaryTargetCaptureName = null,
    string? PrimaryTargetSwizzle = null,
    IReadOnlyDictionary<string, string>? CapturedRegisterSwizzles = null);

/// <summary>
/// Semantic pattern analyzer for DX11 3DMigoto <c>[ShaderRegex*]</c> DXBC assembly patch blocks.
/// Classifies all 27 real-world <c>ShaderRegex</c> groups in the ZZZ corpus into actionable native DX12
/// lowerings (TTL alpha cutout, native <c>ps-t7</c> MatCap <c>Texture2DArray</c> override, primary MRT bake routing)
/// or safe prunings with structured diagnostics.
/// </summary>
public static class ShaderRegexIntentMatcher
{
    private static readonly Regex DclResourceSlotRegex = new(
        @"dcl_resource_(?<kind>[a-z0-9_]+)\s*(?:\([^)]*\))?\s+t(?<slot>\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SampleSwizzleRegex = new(
        @"sample(?:_[a-z0-9]+)?_indexable\(texture2d\)(?:\([^)]*\))?\s+[^,\n]+,\s*[^,\n]+,\s*t(?<slot>\d+)\.(?<swz>[xyzwrgba]{1,4})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NativeTex2DArrayTargetRegex = new(
        @"sample_indexable\(texture2darray\).*?\bt(?<native>\[78\]|7|8)\b",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex MatCapBaseRowRegex = new(
        @"cb(?:\[34\]|[34])[^\r\n]*?\+[^\d\r\n]*?(?<base>\d+)\\?\]\\?\.x\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MatCapOverrideRowRegex = new(
        @"ieq\s+[^,\r\n]+,\s*(?:\$\{[^}]+\}|r\d+\.[xyzw]),\s*l\(\s*(?<rowIdx>\d+)\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MatCapOverrideSliceRegex = new(
        @"mov\s+[^,\r\n]+\.z,\s*l\(\s*(?<slice>\d+(?:\.\d+)?)\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PatternNamedRegCaptureRegex = new(
        @"\(\?<(?<name>[A-Za-z_][A-Za-z0-9_]*)>r\\d\+\)(?:\s*\\\.(?<swz>[xyzw]{1,4}))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PatternDynamicRgbCaptureRegex = new(
        @"\(\?<(?<name>[A-Za-z_][A-Za-z0-9_]*)>r\\d\+\)\\\.\(\?<(?<c0>[A-Za-z_][A-Za-z0-9_]*)>\[xyzw\]\)\(\?<(?<c1>[A-Za-z_][A-Za-z0-9_]*)>\[xyzw\]\)\(\?<(?<c2>[A-Za-z_][A-Za-z0-9_]*)>\[xyzw\]\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RimLightPatternRegex = new(
        @"sqrt(?:\\h\+|\\s\+|\s)+r\\d\+\\?\.(?:\[xyzw\]\{3\}|[xyzw]{3}).*?mul(?:\\h\+|\\s\+|\s)+\(\?<(?<oreg>[A-Za-z_][A-Za-z0-9_]*)>r\\d\+\)\\?\.(?<oswz>[xyzw]{3}),.*?l\\?\(0\\?\.200000",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex MrtO2WPatternRegex = new(
        @"(?:movc?|add|mul|mad|and|or)(?:\\h\+|\\s\+|\s)+o2\\?\.w\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex OutlineMovO0PatternRegex = new(
        @"mov(?:\\h\+|\\s\+|\s)+o0\\?\.(?:\(\?:xyz\|xyzw\)|xyz|xyzw),(?:\\h\+|\\s\+|\s)*\(\?<(?<olreg>[A-Za-z_][A-Za-z0-9_]*)>r\\d\+\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex OutputO2WWriteRegex = new(
        @"^[ \t]*[a-z0-9_]+\s+o2\.w\s*,",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex OutputOtherThanO2WWriteRegex = new(
        @"^[ \t]*[a-z0-9_]+\s+o(?:[013-7]\.[xyzw]+|2\.[xyz]+)\s*,",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex OutputOutlineWriteRegex = new(
        @"^[ \t]*[a-z0-9_]+\s+o(?:0\.[xyzw]+|1\.w)\s*,",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex OutputOtherThanOutlineWriteRegex = new(
        @"^[ \t]*[a-z0-9_]+\s+o(?:[2-7]\.[xyzw]+|1\.[xyz]+)\s*,",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex ReplaceWriteAnyCaptureRegex = new(
        @"^[ \t]*(?:mov|mov_sat|movc|add|add_sat|mul|mul_sat|mad|mad_sat|div|div_sat|min|max)\s+\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)\}\.(?<swz>(?:\$\{[A-Za-z_][A-Za-z0-9_]*\}|[xyzw]{1,4}))\s*,",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex ReplaceSelfDp3CaptureRegex = new(
        @"\bdp3\s+[^,\r\n]+,\s*\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)\}\.[xyzw]{4}\s*,\s*\$\{\k<name>\}\.[xyzw]{4}\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReplaceAnyDp3CaptureRegex = new(
        @"\bdp3\s+[^,\r\n]+,\s*(?<lhs>[^,\r\n]+),\s*(?<rhs>[^,\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SpliceMarkerLineRegex = new(
        @"^[ \t]*\$\{(?<marker>[A-Za-z_][A-Za-z0-9_]*)\}[ \t]*$",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex ReplaceWriteCaptureRegex = new(
        @"^[ \t]*(?:mov|mov_sat|movc|add|add_sat|mul|mul_sat|mad|mad_sat|div|div_sat|min|max)\s+\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)\}\.(?<swz>[xyzw]{3,4})\s*,",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex ReplaceDp3CapturePairRegex = new(
        @"\bdp3\s+[^,\r\n]+,\s*\$\{(?<aName>[A-Za-z_][A-Za-z0-9_]*)\}\.[xyzw]{4}\s*,\s*\$\{(?<bName>[A-Za-z_][A-Za-z0-9_]*)\}\.[xyzw]{4}\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReplaceIniParamsLoadSlotRegex = new(
        @"\bld_indexable\((?:texture1d|buffer)\)(?:\([^)]*\))?\s+[^,\r\n]+,\s*l\(\s*(?<slot>\d+)\b[^)]*\),\s*t120\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex OutputRegisterWriteRegex = new(
        @"^[ \t]*[a-z0-9_]+\s+o[0-7]\.[xyzw]+\s*,",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex PatternOutputOrRimStageRegex = new(
        @"(?:\b(?:movc?|and)(?:\s+|\\h\+?|\\s\+?)\s*o[0-7]\\?\.|\bl\\?\(\s*0\\?\.200000)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReplaceGameCbReadRegex = new(
        @"\bcb(?:[0-9]|1[0-3])\s*\[",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<MatchedShaderRegexIntent> AnalyzeDocuments(IEnumerable<IniDocumentNode> docs)
    {
        var results = new List<MatchedShaderRegexIntent>();

        foreach (var doc in docs)
        {
            var groups = new Dictionary<string, (
                IniSectionNode? Root,
                string? Pattern,
                string? InsertDecls,
                string? Replace)>(StringComparer.OrdinalIgnoreCase);

            foreach (var sec in doc.Sections)
            {
                switch (sec.Kind)
                {
                    case IniSectionKind.ShaderRegex:
                    {
                        groups.TryGetValue(sec.Name, out var cur);
                        groups[sec.Name] = (sec, cur.Pattern, cur.InsertDecls, cur.Replace);
                        break;
                    }
                    case IniSectionKind.ShaderRegexPattern:
                    {
                        var baseName = StripSuffix(sec.Name, ".Pattern");
                        groups.TryGetValue(baseName, out var cur);
                        groups[baseName] = (cur.Root, sec.RawPayloadBody ?? string.Empty, cur.InsertDecls, cur.Replace);
                        break;
                    }
                    case IniSectionKind.ShaderRegexInsertDeclarations:
                    {
                        var baseName = StripSuffix(sec.Name, ".InsertDeclarations");
                        groups.TryGetValue(baseName, out var cur);
                        groups[baseName] = (cur.Root, cur.Pattern, sec.RawPayloadBody ?? string.Empty, cur.Replace);
                        break;
                    }
                    case IniSectionKind.ShaderRegexReplace:
                    {
                        var baseName = StripSuffix(StripSuffix(sec.Name, ".Replace"), ".Pattern");
                        groups.TryGetValue(baseName, out var cur);
                        groups[baseName] = (cur.Root, cur.Pattern, cur.InsertDecls, sec.RawPayloadBody ?? string.Empty);
                        break;
                    }
                }
            }

            foreach (var (baseName, grp) in groups)
            {
                results.Add(ClassifyGroup(baseName, doc.SourcePath, grp.Root, grp.Pattern, grp.InsertDecls, grp.Replace));
            }
        }

        return results;
    }

    private static MatchedShaderRegexIntent ClassifyGroup(
        string baseName,
        string sourceIniPath,
        IniSectionNode? root,
        string? patternText,
        string? insertDeclsText,
        string? replaceText)
    {
        string? shaderModel = null;
        string? filterIndex = null;
        var hasCheckIb = false;
        var tempNames = new List<string>();

        if (root is not null)
        {
            foreach (var stmt in root.Statements)
            {
                if (stmt is not IniAssignmentStmt a) continue;
                if (a.LeftTarget.Equals("shader_model", StringComparison.OrdinalIgnoreCase))
                {
                    shaderModel = a.RightRawValue.Trim();
                }
                else if (a.LeftTarget.Equals("filter_index", StringComparison.OrdinalIgnoreCase))
                {
                    filterIndex = a.RightRawValue.Trim();
                }
                else if (a.LeftTarget.Equals("temps", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var tok in a.RightRawValue.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries))
                    {
                        var t = tok.Trim();
                        if (t.Length > 0 && !tempNames.Contains(t, StringComparer.OrdinalIgnoreCase))
                        {
                            tempNames.Add(t);
                        }
                    }
                }
                else if (a.LeftTarget.Equals("checktextureoverride", StringComparison.OrdinalIgnoreCase)
                         && a.RightRawValue.Trim().Equals("ib", StringComparison.OrdinalIgnoreCase))
                {
                    hasCheckIb = true;
                }
            }
        }

        if (hasCheckIb && string.IsNullOrWhiteSpace(patternText) && string.IsNullOrWhiteSpace(replaceText))
        {
            return new MatchedShaderRegexIntent(
                baseName,
                sourceIniPath,
                ShaderRegexIntentKind.NativeDrawChainArm,
                "Native DX12 IB draw-chain arming directive",
                shaderModel,
                filterIndex,
                [],
                [],
                MatCapHighSlot: null,
                TargetNativeMatCapSlot: null);
        }

        var decls = insertDeclsText ?? string.Empty;
        var pat = patternText ?? string.Empty;
        var rep = replaceText ?? string.Empty;

        var highSlots = new List<int>();
        var tex2DArrayHighSlots = new List<int>();
        var tex2DHighSlots = new List<int>();
        var bufferHighSlots = new List<int>();

        foreach (Match dm in DclResourceSlotRegex.Matches(decls))
        {
            if (!int.TryParse(dm.Groups["slot"].Value, out var slot) || slot == 120)
            {
                continue;
            }
            if (slot >= 16)
            {
                if (!highSlots.Contains(slot)) highSlots.Add(slot);
                var kind = dm.Groups["kind"].Value.ToLowerInvariant();
                if (kind == "texture2darray")
                {
                    if (!tex2DArrayHighSlots.Contains(slot)) tex2DArrayHighSlots.Add(slot);
                }
                else if (kind == "texture2d")
                {
                    if (!tex2DHighSlots.Contains(slot)) tex2DHighSlots.Add(slot);
                }
                else if (kind == "buffer")
                {
                    if (!bufferHighSlots.Contains(slot)) bufferHighSlots.Add(slot);
                }
            }
        }

        // Intent B: MatCap Texture2DArray override (e.g. `dcl_resource_texture2darray t38` replacing `sample_indexable(texture2darray) ... t[78]`).
        if (tex2DArrayHighSlots.Count > 0
            && (NativeTex2DArrayTargetRegex.IsMatch(pat) || rep.Contains("sample_indexable(texture2darray)", StringComparison.OrdinalIgnoreCase)))
        {
            var highSlot = tex2DArrayHighSlots[0];
            int? overrideCbvRow = null;
            float? overrideSlice = null;
            var baseMatch = MatCapBaseRowRegex.Match(pat);
            var rowMatch = MatCapOverrideRowRegex.Match(rep);
            var sliceMatch = MatCapOverrideSliceRegex.Match(rep);
            if (baseMatch.Success && rowMatch.Success && sliceMatch.Success
                && int.TryParse(baseMatch.Groups["base"].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var baseRow)
                && int.TryParse(rowMatch.Groups["rowIdx"].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var rowIdx)
                && float.TryParse(sliceMatch.Groups["slice"].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sliceVal)
                && baseRow is >= 0 and <= 64
                && rowIdx is >= 0 and <= 15
                && sliceVal is >= 0f and < 50f)
            {
                overrideCbvRow = baseRow + rowIdx;
                overrideSlice = sliceVal;
            }

            return new MatchedShaderRegexIntent(
                baseName,
                sourceIniPath,
                ShaderRegexIntentKind.MatCapArrayOverride,
                $"Overrides ZZZ character MatCap Texture2DArray via ps-t{highSlot} -> lowered to native ps-t7 Direct-Draw SRV",
                shaderModel,
                filterIndex,
                highSlots,
                [],
                MatCapHighSlot: highSlot,
                TargetNativeMatCapSlot: 7,
                MatCapOverrideCbvRow: overrideCbvRow,
                MatCapOverrideSlice: overrideSlice);
        }

        // Intent C: High-slot multi-texture baked MRT / mipmap surface overlay (`t41, t48, t49, t62..t76`).
        // Must be checked BEFORE Intent A because large multi-mip surface overlays may contain incidental `discard` instructions,
        // but must NOT swallow Albedo surface bake injections that patch a captured Diffuse register via high-slot textures.
        var hasClassicMrtMipSlots = highSlots.Any(s => s is 41 or 48 or 49 or 62 or 63 or 64);
        if (tex2DHighSlots.Count >= 4 && hasClassicMrtMipSlots)
        {
            return new MatchedShaderRegexIntent(
                baseName,
                sourceIniPath,
                ShaderRegexIntentKind.BakedMrtSurfaceOverlay,
                $"DXBC multi-mip MRT surface overlay ({highSlots.Count} high SRV slots); primary baked PBR maps routed natively via ps-t3..6",
                shaderModel,
                filterIndex,
                highSlots,
                [],
                MatCapHighSlot: null,
                TargetNativeMatCapSlot: null);
        }

        // Intent E: Self-contained DXBC Albedo surface injection (e.g. real-time sheer stockings / layered pattern /
        // decal / tattoo engines) that reads high-slot Texture2D inputs + optional IniParams (t120) and writes back
        // into a captured 3/4-component Diffuse/Albedo register without writing MRT outputs (o0..o7) or private game CBs.
        var hasDiscard = rep.Contains("discard_nz", StringComparison.OrdinalIgnoreCase)
                         || rep.Contains("discard_z", StringComparison.OrdinalIgnoreCase);
        var hasGameCbRead = ReplaceGameCbReadRegex.IsMatch(rep);
        var hasOutputWrite = OutputRegisterWriteRegex.IsMatch(rep);
        var rimMatch = RimLightPatternRegex.Match(pat);
        var isMrtO2W = tex2DHighSlots.Count >= 1
                       && !hasDiscard
                       && !hasGameCbRead
                       && MrtO2WPatternRegex.IsMatch(pat)
                       && OutputO2WWriteRegex.IsMatch(rep)
                       && !OutputOtherThanO2WWriteRegex.IsMatch(rep);
        var outlineMatch = OutlineMovO0PatternRegex.Match(pat);
        var isOutline = tex2DHighSlots.Count >= 1
                        && !hasDiscard
                        && !hasGameCbRead
                        && outlineMatch.Success
                        && Regex.IsMatch(pat, @"v1\\?\.xy", RegexOptions.IgnoreCase)
                        && Regex.IsMatch(pat, @"o1\\?\.w", RegexOptions.IgnoreCase)
                        && !OutputOtherThanOutlineWriteRegex.IsMatch(rep);

        var capturedRegs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match cm in PatternNamedRegCaptureRegex.Matches(pat))
        {
            var cName = cm.Groups["name"].Value;
            var cSwz = cm.Groups["swz"].Success ? cm.Groups["swz"].Value.ToLowerInvariant() : "xyz";
            if (!capturedRegs.ContainsKey(cName))
            {
                capturedRegs[cName] = cSwz;
            }
        }
        var dynamicRgbCaps = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (Match dm in PatternDynamicRgbCaptureRegex.Matches(pat))
        {
            dynamicRgbCaps[dm.Groups["name"].Value] =
            [
                dm.Groups["c0"].Value,
                dm.Groups["c1"].Value,
                dm.Groups["c2"].Value
            ];
        }

        var iniSlots = ReplaceIniParamsLoadSlotRegex.Matches(rep)
            .Cast<Match>()
            .Select(m => int.TryParse(m.Groups["slot"].Value, out var sl) ? sl : -1)
            .Where(sl => sl >= 0)
            .Distinct()
            .OrderBy(sl => sl)
            .ToList();

        // Intent F: Inline Rim Light injection (`sqrt` -> `mul (?<oreg>rN).<oswz>, ..., l(0.200000`).
        if (tex2DHighSlots.Count >= 1
            && !hasDiscard
            && !hasGameCbRead
            && !hasOutputWrite
            && rimMatch.Success)
        {
            var oreg = rimMatch.Groups["oreg"].Value;
            var oswz = rimMatch.Groups["oswz"].Value.ToLowerInvariant();
            if (Regex.IsMatch(rep, @"\$\{" + Regex.Escape(oreg) + @"\}\.[xyzw]{3,4}", RegexOptions.IgnoreCase))
            {
                return new MatchedShaderRegexIntent(
                    baseName,
                    sourceIniPath,
                    ShaderRegexIntentKind.RimLightInlineInjection,
                    $"DXBC Rim light inline injection (${{{oreg}}}.{oswz}, {tex2DHighSlots.Count} high SRV slot(s)) -> eligible for PB_DXIL_INLINE_V2 stage toon_rim",
                    shaderModel,
                    filterIndex,
                    highSlots,
                    [],
                    MatCapHighSlot: null,
                    TargetNativeMatCapSlot: null,
                    PatternText: pat,
                    InsertDeclarationsText: decls,
                    ReplaceText: rep,
                    TempNames: tempNames,
                    ReferencedIniParamSlots: iniSlots,
                    PrimaryTargetCaptureName: oreg,
                    PrimaryTargetSwizzle: oswz,
                    CapturedRegisterSwizzles: capturedRegs);
            }
        }

        // Intent G: Inline MRT o2.w injection (`movc o2.w` anchor, writes `o2.w`).
        if (isMrtO2W)
        {
            return new MatchedShaderRegexIntent(
                baseName,
                sourceIniPath,
                ShaderRegexIntentKind.MrtO2WInlineInjection,
                $"DXBC MRT o2.w inline injection ({tex2DHighSlots.Count} high SRV slot(s)) -> eligible for PB_DXIL_INLINE_V2 stage toon_mrt_o2w",
                shaderModel,
                filterIndex,
                highSlots,
                [],
                MatCapHighSlot: null,
                TargetNativeMatCapSlot: null,
                PatternText: pat,
                InsertDeclarationsText: decls,
                ReplaceText: rep,
                TempNames: tempNames,
                ReferencedIniParamSlots: iniSlots,
                PrimaryTargetCaptureName: "o2",
                PrimaryTargetSwizzle: "w",
                CapturedRegisterSwizzles: capturedRegs);
        }

        // Intent H: Inline Outline PS injection (`v1.xy` + `o1.w` + `mov o0.xyz, (?<olreg>rN)`).
        if (isOutline)
        {
            var olreg = outlineMatch.Groups["olreg"].Value;
            var mutatesOlreg = Regex.IsMatch(rep, @"\$\{" + Regex.Escape(olreg) + @"\}\.[xyzw]{3,4}", RegexOptions.IgnoreCase);
            if (mutatesOlreg || OutputOutlineWriteRegex.IsMatch(rep))
            {
                return new MatchedShaderRegexIntent(
                    baseName,
                    sourceIniPath,
                    ShaderRegexIntentKind.OutlineInlineInjection,
                    $"DXBC Outline inline injection (${{{olreg}}}.xyz/o1.w, {tex2DHighSlots.Count} high SRV slot(s)) -> eligible for PB_DXIL_INLINE_V2 stage outline_main",
                    shaderModel,
                    filterIndex,
                    highSlots,
                    [],
                    MatCapHighSlot: null,
                    TargetNativeMatCapSlot: null,
                    PatternText: pat,
                    InsertDeclarationsText: decls,
                    ReplaceText: rep,
                    TempNames: tempNames,
                    ReferencedIniParamSlots: iniSlots,
                    PrimaryTargetCaptureName: olreg,
                    PrimaryTargetSwizzle: "xyz",
                    CapturedRegisterSwizzles: capturedRegs);
            }
        }

        if (tex2DHighSlots.Count >= 1
            && !hasDiscard
            && !hasOutputWrite
            && !PatternOutputOrRimStageRegex.IsMatch(pat)
            && !hasGameCbRead)
        {
            string? albedoCap = null;
            string? albedoSwz = null;
            var writeMatches = ReplaceWriteCaptureRegex.Matches(rep);
            for (var wi = writeMatches.Count - 1; wi >= 0; wi--)
            {
                var wm = writeMatches[wi];
                var cand = wm.Groups["name"].Value;
                if (capturedRegs.ContainsKey(cand) && !dynamicRgbCaps.ContainsKey(cand))
                {
                    albedoCap = cand;
                    albedoSwz = wm.Groups["swz"].Value.ToLowerInvariant();
                    break;
                }
            }

            if (!string.IsNullOrEmpty(albedoCap))
            {
                string? normalCap = null;
                string? viewCap = null;
                var dp3Match = ReplaceDp3CapturePairRegex.Match(rep);
                if (dp3Match.Success)
                {
                    var aName = dp3Match.Groups["aName"].Value;
                    var bName = dp3Match.Groups["bName"].Value;
                    if (capturedRegs.ContainsKey(aName) && capturedRegs.ContainsKey(bName)
                        && !aName.Equals(albedoCap, StringComparison.OrdinalIgnoreCase)
                        && !bName.Equals(albedoCap, StringComparison.OrdinalIgnoreCase))
                    {
                        normalCap = aName;
                        viewCap = bName;
                    }
                }

                // Detect LightCaptureName (read-only named capture normalized via `dp3 dst, ${light}, ${light}` or read in `dp3`).
                var tempSet = new HashSet<string>(tempNames, StringComparer.OrdinalIgnoreCase);
                bool IsCandidateLightCap(string name) =>
                    capturedRegs.ContainsKey(name)
                    && !tempSet.Contains(name)
                    && !name.Equals(albedoCap, StringComparison.OrdinalIgnoreCase)
                    && !(normalCap is not null && name.Equals(normalCap, StringComparison.OrdinalIgnoreCase))
                    && !(viewCap is not null && name.Equals(viewCap, StringComparison.OrdinalIgnoreCase))
                    && !dynamicRgbCaps.ContainsKey(name);

                string? lightCap = null;
                foreach (Match sm in ReplaceSelfDp3CaptureRegex.Matches(rep))
                {
                    var cand = sm.Groups["name"].Value;
                    if (IsCandidateLightCap(cand))
                    {
                        lightCap = cand;
                        break;
                    }
                }
                if (lightCap is null)
                {
                    foreach (Match dm in ReplaceAnyDp3CaptureRegex.Matches(rep))
                    {
                        foreach (var side in new[] { dm.Groups["lhs"].Value, dm.Groups["rhs"].Value })
                        {
                            var cm = Regex.Match(side.Trim(), @"^\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)\}\.");
                            if (cm.Success && IsCandidateLightCap(cm.Groups["name"].Value))
                            {
                                lightCap = cm.Groups["name"].Value;
                                break;
                            }
                        }
                        if (lightCap is not null) break;
                    }
                }

                // Detect post-albedo splice sub-stage captures (shade after ${ramp}, paint after ${tone}).
                var (shadeCap, shadeSwz, paintCap, paintChannels) = ExtractPostAlbedoStageCaptures(
                    rep,
                    albedoCap,
                    capturedRegs,
                    dynamicRgbCaps,
                    tempSet);

                return new MatchedShaderRegexIntent(
                    baseName,
                    sourceIniPath,
                    ShaderRegexIntentKind.AlbedoSurfaceBakeInjection,
                    $"DXBC Albedo surface injection (${{{albedoCap}}}.{albedoSwz}, {tex2DHighSlots.Count} high SRV slot(s)) -> eligible for SM6 Compute offscreen bake lifting",
                    shaderModel,
                    filterIndex,
                    highSlots,
                    [],
                    MatCapHighSlot: null,
                    TargetNativeMatCapSlot: null,
                    PatternText: pat,
                    InsertDeclarationsText: decls,
                    ReplaceText: rep,
                    TempNames: tempNames,
                    AlbedoCaptureName: albedoCap,
                    NormalCaptureName: normalCap,
                    ViewCaptureName: viewCap,
                    AlbedoWriteSwizzle: albedoSwz,
                    ReferencedIniParamSlots: iniSlots,
                    LightCaptureName: lightCap,
                    ShadeCaptureName: shadeCap,
                    ShadeCaptureSwizzle: shadeSwz,
                    PaintCaptureName: paintCap,
                    PaintChannelCaptureNames: paintChannels,
                    CapturedRegisterSwizzles: capturedRegs);
            }
        }

        // Intent A: Alpha cutout / translucency discard (`discard_nz` / `discard_z` sampling high-slot Texture2D mask `t44`/`t45`).
        if (tex2DHighSlots.Count > 0
            && (rep.Contains("discard_nz", StringComparison.OrdinalIgnoreCase)
                || rep.Contains("discard_z", StringComparison.OrdinalIgnoreCase)))
        {
            var maskSlots = new List<ShaderRegexMaskSlotInfo>();
            var sampleMatches = SampleSwizzleRegex.Matches(rep).Cast<Match>().ToList();
            for (var mi = 0; mi < sampleMatches.Count; mi++)
            {
                var sm = sampleMatches[mi];
                if (!int.TryParse(sm.Groups["slot"].Value, out var sNum) || !tex2DHighSlots.Contains(sNum))
                {
                    continue;
                }
                var ch = SwizzleCharToChannel(sm.Groups["swz"].Value[0]);
                var winStart = sm.Index + sm.Length;
                var winEnd = mi + 1 < sampleMatches.Count ? sampleMatches[mi + 1].Index : rep.Length;
                var window = winEnd > winStart ? rep[winStart..winEnd] : string.Empty;

                var hasDiscardZ = window.Contains("discard_z", StringComparison.OrdinalIgnoreCase);
                var hasDiscardNz = window.Contains("discard_nz", StringComparison.OrdinalIgnoreCase);
                var isSplitSheer = hasDiscardZ && hasDiscardNz;

                // Standard opacity cutout discards when sampled value < threshold (`lt` + `discard_nz` or `ge` + `discard_z` -> invert=1 in TTLib);
                // transparency map discards when sampled value >= threshold (`ge`/`gt` + `discard_nz` without `discard_z` -> invert=0 in TTLib).
                var isHighValueDiscarded = !isSplitSheer
                    && hasDiscardNz
                    && !hasDiscardZ
                    && Regex.IsMatch(window, @"\b(?:ge|gt)\b", RegexOptions.IgnoreCase)
                    && !Regex.IsMatch(window, @"\blt\b", RegexOptions.IgnoreCase);
                var opacityInvert = isHighValueDiscarded ? 0 : 1;

                double? thresholdLit = null;
                var threshM = Regex.Match(window, @"\b(?:lt|ge|gt|le)\s+[^,\n]+,\s*[^,\n]+,\s*l\((?<lit>[0-9]*\.?[0-9]+)\)", RegexOptions.IgnoreCase);
                if (threshM.Success
                    && double.TryParse(threshM.Groups["lit"].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedThresh))
                {
                    thresholdLit = parsedThresh;
                }

                if (!maskSlots.Any(x => x.SlotNumber == sNum))
                {
                    maskSlots.Add(new ShaderRegexMaskSlotInfo(sNum, ch, opacityInvert, isSplitSheer, thresholdLit));
                }
            }

            foreach (var hs in tex2DHighSlots)
            {
                if (!maskSlots.Any(x => x.SlotNumber == hs))
                {
                    maskSlots.Add(new ShaderRegexMaskSlotInfo(hs, 3, OpacityInvert: 1, IsSplitSheerMask: false, ThresholdLiteral: null));
                }
            }

            int? splitParamSlot = null;
            var splitParamAlphaComp = 2;
            if (bufferHighSlots.Count > 0 && maskSlots.Any(m => m.IsSplitSheerMask))
            {
                var ldM = Regex.Match(
                    rep,
                    @"ld_indexable\(buffer\)(?:\([^)]*\))?\s+(?<reg>\$\{[A-Za-z0-9_]+\}|r\d+)\.[xyzwrgba]+,\s*[^,\n]+,\s*t(?<bslot>\d+)\b",
                    RegexOptions.IgnoreCase);
                if (ldM.Success
                    && int.TryParse(ldM.Groups["bslot"].Value, out var bSlot)
                    && bufferHighSlots.Contains(bSlot))
                {
                    splitParamSlot = bSlot;
                    var regEsc = Regex.Escape(ldM.Groups["reg"].Value);
                    var mulM = Regex.Match(
                        rep,
                        @"mul(?:_sat)?\s+[^,\n]+,\s*[^,\n]+,\s*" + regEsc + @"\.(?<comp>[xyzwrgba])\b",
                        RegexOptions.IgnoreCase);
                    if (mulM.Success)
                    {
                        splitParamAlphaComp = SwizzleCharToChannel(mulM.Groups["comp"].Value[0]);
                    }
                }
                else
                {
                    splitParamSlot = bufferHighSlots[0];
                }
            }

            return new MatchedShaderRegexIntent(
                baseName,
                sourceIniPath,
                ShaderRegexIntentKind.AlphaCutoutDiscard,
                $"Alpha cutout discard mask on slot(s) [{string.Join(", ", maskSlots.Select(m => $"ps-t{m.SlotNumber}(ch={m.SampleChannel},inv={m.OpacityInvert}{(m.IsSplitSheerMask ? ",split" : "")})"))}] -> lowered to CommandList\\PB\\TTLDraw",
                shaderModel,
                filterIndex,
                highSlots,
                maskSlots,
                MatCapHighSlot: null,
                TargetNativeMatCapSlot: null,
                SplitParamBufferSlot: splitParamSlot,
                SplitParamAlphaComponent: splitParamAlphaComp);
        }

        // Intent D: Arbitrary SM5.0 DXBC procedural injection (e.g. UV scroll, reflection row tweak).
        return new MatchedShaderRegexIntent(
            baseName,
            sourceIniPath,
            ShaderRegexIntentKind.CustomProceduralInjection,
            "DX11 SM5.0 DXBC assembly regex patch (not applicable to DX12 SM6 DXIL; safely stripped)",
            shaderModel,
            filterIndex,
            highSlots,
            [],
            MatCapHighSlot: null,
            TargetNativeMatCapSlot: null);
    }

    private static (string? ShadeCap, string? ShadeSwz, string? PaintCap, IReadOnlyList<string>? PaintChannels) ExtractPostAlbedoStageCaptures(
        string rep,
        string albedoCap,
        IReadOnlyDictionary<string, string> capturedRegs,
        IReadOnlyDictionary<string, string[]> dynamicRgbCaps,
        HashSet<string> tempSet)
    {
        var norm = rep.Replace("\r\n", "\n", StringComparison.Ordinal);
        var albedoWriteIdx = norm.LastIndexOf("${" + albedoCap + "}.", StringComparison.OrdinalIgnoreCase);
        if (albedoWriteIdx < 0)
        {
            return (null, null, null, null);
        }

        var markers = SpliceMarkerLineRegex.Matches(norm)
            .Cast<Match>()
            .Where(m => m.Index > albedoWriteIdx)
            .ToList();
        if (markers.Count == 0)
        {
            return (null, null, null, null);
        }

        string? shadeCap = null;
        string? shadeSwz = null;
        string? paintCap = null;
        IReadOnlyList<string>? paintChannels = null;

        for (var mi = 0; mi < markers.Count; mi++)
        {
            var start = markers[mi].Index + markers[mi].Length;
            var end = mi + 1 < markers.Count ? markers[mi + 1].Index : norm.Length;
            var slice = end > start ? norm[start..end] : string.Empty;
            if (string.IsNullOrWhiteSpace(slice)) continue;

            var markerName = markers[mi].Groups["marker"].Value;
            foreach (Match wm in ReplaceWriteAnyCaptureRegex.Matches(slice))
            {
                var cand = wm.Groups["name"].Value;
                var swzRaw = wm.Groups["swz"].Value;
                if (tempSet.Contains(cand) || cand.Equals(albedoCap, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (dynamicRgbCaps.TryGetValue(cand, out var dynChs))
                {
                    paintCap ??= cand;
                    paintChannels ??= dynChs;
                }
                else if (capturedRegs.ContainsKey(cand))
                {
                    if (markerName.Equals("tone", StringComparison.OrdinalIgnoreCase) && swzRaw.Length >= 3)
                    {
                        paintCap ??= cand;
                        paintChannels ??= ["x", "y", "z"];
                    }
                    else if (shadeCap is null && !swzRaw.StartsWith("${", StringComparison.Ordinal))
                    {
                        shadeCap = cand;
                        shadeSwz = swzRaw.ToLowerInvariant();
                    }
                }
            }
        }

        return (shadeCap, shadeSwz, paintCap, paintChannels);
    }

    private static int SwizzleCharToChannel(char c) => char.ToLowerInvariant(c) switch
    {
        'x' or 'r' => 0,
        'y' or 'g' => 1,
        'z' or 'b' => 2,
        _ => 3
    };

    private static string StripSuffix(string name, string suffix) =>
        name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? name[..^suffix.Length]
            : name;
}
