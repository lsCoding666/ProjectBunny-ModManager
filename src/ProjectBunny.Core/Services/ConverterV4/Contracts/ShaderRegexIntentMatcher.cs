using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.ConverterV4.Ast;

namespace ProjectBunny.Core.Services.ConverterV4.Contracts;

public enum ShaderRegexIntentKind
{
    NativeDrawChainArm = 0,
    AlphaCutoutDiscard,
    MatCapArrayOverride,
    BakedMrtSurfaceOverlay,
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
    float? MatCapOverrideSlice = null);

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
        // Must be checked BEFORE Intent A because large multi-mip surface overlays may contain incidental `discard` instructions.
        if (tex2DHighSlots.Count >= 4
            && (rep.Contains("deriv_rtx_coarse", StringComparison.OrdinalIgnoreCase)
                || highSlots.Any(s => s is 41 or 48 or 49 or 62 or 63 or 64)))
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
