using System.Text;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.ConverterV4.Contracts;

namespace ProjectBunny.Core.Services.ConverterV4.Reflection;

internal sealed record DxbcInlineStageHlsl(
    string StageName,
    string HlslSource,
    IReadOnlyList<int> ReferencedAuxTexSlots,
    IReadOnlyList<int> ReferencedIniParamSlots,
    bool UsesIniParams,
    bool UsesLight,
    bool UsesNormal,
    bool UsesView,
    int LiftedInstructionCount);

internal sealed record DxbcInlinePsLiftResult(
    bool Succeeded,
    string? FailureReason,
    IReadOnlyList<DxbcInlineStageHlsl> Stages,
    IReadOnlyList<int> GroupAuxTexSlots,
    bool UsesIniParams,
    int CarryFloat4Count);

internal static partial class DxbcAsmToHlslLifter
{
    private const int MaxInlineAuxSrvs = 16;
    private const int MaxInlineCarryFloat4s = 3;
    private const int MaxInlineCarryScalars = MaxInlineCarryFloat4s * 4;
    private const int MaxIniParamsIndex = 511;

    private static readonly Regex InlineOutputRegRegex = new(
        @"^o(?<idx>[0-7])\.(?<swz>[xyzwrgba]{1,4})$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex InlineSampleKindRegex = new(
        @"^sample(?:_(?<kind>[a-z0-9]+))?_indexable\(texture2d\)(?:\([^)]*\))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Lifts a Toon <see cref="ShaderRegexIntentKind.AlbedoSurfaceBakeInjection"/> intent plus optional
    /// companion <c>toon_rim</c> and <c>toon_mrt_o2w</c> intents into canonical SM6 <c>ps_6_0</c> inline helper stages
    /// conforming strictly to the <c>PB_DXIL_INLINE_V2</c> ABI contract.
    /// </summary>
    public static DxbcInlinePsLiftResult TryLiftToInlinePsStages(
        MatchedShaderRegexIntent toonIntent,
        MatchedShaderRegexIntent? rimIntent = null,
        MatchedShaderRegexIntent? o2wIntent = null)
    {
        if (toonIntent.Kind != ShaderRegexIntentKind.AlbedoSurfaceBakeInjection
            || string.IsNullOrWhiteSpace(toonIntent.ReplaceText)
            || string.IsNullOrWhiteSpace(toonIntent.AlbedoCaptureName))
        {
            return new DxbcInlinePsLiftResult(false, "Toon intent is missing ReplaceText or AlbedoCaptureName.", [], [], false, 0);
        }

        // Split Toon ReplaceText into sequential blocks A (toon_albedo), B (toon_cel_shade), C (toon_paint).
        var (blockA, blockB, blockC) = SplitToonReplaceBlocks(toonIntent);
        if (blockA.Count == 0)
        {
            return new DxbcInlinePsLiftResult(false, "Toon ReplaceText produced an empty toon_albedo block.", [], [], false, 0);
        }

        // Pre-scan all stages in this manifest to build a unified sorted high-slot (t70..t119) SRV mapping 0..K-1.
        var allAuxSlots = new SortedSet<int>();
        var allDeclaredSlotsByIntent = new Dictionary<MatchedShaderRegexIntent, HashSet<int>>();
        foreach (var it in new[] { toonIntent, rimIntent, o2wIntent })
        {
            if (it is null) continue;
            var decl = CollectDeclaredTex2DSlots(it);
            allDeclaredSlotsByIntent[it] = decl;
            foreach (var sl in ScanReferencedTex2DSlots(it.ReplaceText ?? string.Empty, decl))
            {
                if (sl is < 70 or > 119)
                {
                    return new DxbcInlinePsLiftResult(false, $"Texture slot t{sl} is outside inline aux SRV range t70..t119.", [], [], false, 0);
                }
                allAuxSlots.Add(sl);
            }
        }

        if (allAuxSlots.Count > MaxInlineAuxSrvs)
        {
            return new DxbcInlinePsLiftResult(false, $"Group references {allAuxSlots.Count} aux textures (> {MaxInlineAuxSrvs} limit).", [], [], false, 0);
        }

        var groupAuxList = allAuxSlots.ToList();
        var auxIndexBySlot = new Dictionary<int, int>();
        for (var i = 0; i < groupAuxList.Count; i++)
        {
            auxIndexBySlot[groupAuxList[i]] = i;
        }

        // Cross-stage liveness analysis across Toon Block A -> Block B / Block C.
        var toonTempSet = new HashSet<string>(toonIntent.TempNames ?? [], StringComparer.OrdinalIgnoreCase);
        var reservedToonCaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            toonIntent.AlbedoCaptureName!,
            "v0",
            "v1"
        };
        if (!string.IsNullOrEmpty(toonIntent.NormalCaptureName)) reservedToonCaps.Add(toonIntent.NormalCaptureName);
        if (!string.IsNullOrEmpty(toonIntent.ViewCaptureName)) reservedToonCaps.Add(toonIntent.ViewCaptureName);
        if (!string.IsNullOrEmpty(toonIntent.LightCaptureName)) reservedToonCaps.Add(toonIntent.LightCaptureName);
        if (!string.IsNullOrEmpty(toonIntent.ShadeCaptureName)) reservedToonCaps.Add(toonIntent.ShadeCaptureName);
        if (!string.IsNullOrEmpty(toonIntent.PaintCaptureName)) reservedToonCaps.Add(toonIntent.PaintCaptureName);

        var writtenInA = CollectWrittenChannels(blockA, reservedToonCaps);
        var liveInB = blockB.Count > 0 ? CollectLiveInChannels(blockB, reservedToonCaps) : new HashSet<(string Var, char Comp)>();
        var liveInC = blockC.Count > 0 ? CollectLiveInChannels(blockC, reservedToonCaps) : new HashSet<(string Var, char Comp)>();
        var writtenInB = blockB.Count > 0 ? CollectWrittenChannels(blockB, reservedToonCaps) : new HashSet<(string Var, char Comp)>();

        // Reject if Block C depends on a value written by Block B (only toon_albedo exports carry0..2 in ABI V2).
        foreach (var ch in liveInC)
        {
            if (writtenInB.Contains(ch) && !writtenInA.Contains(ch))
            {
                return new DxbcInlinePsLiftResult(false, $"Stage toon_paint reads channel {ch.Var}.{ch.Comp} produced by toon_cel_shade (unsupported carry direction).", [], [], false, 0);
            }
        }

        var carryChannels = liveInB.Union(liveInC)
            .Where(writtenInA.Contains)
            .OrderBy(c => c.Var, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => CompOrder(c.Comp))
            .ToList();

        if (carryChannels.Count > MaxInlineCarryScalars)
        {
            return new DxbcInlinePsLiftResult(false, $"Cross-stage live-out requires {carryChannels.Count} scalar channels (> {MaxInlineCarryScalars} max for 3 float4 carriers).", [], [], false, 0);
        }

        var carryFloat4Count = (carryChannels.Count + 3) / 4;
        var stages = new List<DxbcInlineStageHlsl>(5);
        var manifestUsesIni = false;

        // Stage 1: toon_albedo
        var toonDecl = allDeclaredSlotsByIntent[toonIntent];
        var albedoSwz3 = NormalizeTarget3(toonIntent.AlbedoWriteSwizzle);
        var albedoRes = LiftSingleInlineStage(
            stageName: "toon_albedo",
            lines: blockA,
            declaredTexSlots: toonDecl,
            auxIndexBySlot: auxIndexBySlot,
            groupAuxList: groupAuxList,
            tempNames: toonTempSet,
            primaryCapName: toonIntent.AlbedoCaptureName!,
            primaryCapSwz: albedoSwz3,
            primaryIsOutputReg: false,
            primaryIsScalar: false,
            normalCapName: toonIntent.NormalCaptureName,
            viewCapName: toonIntent.ViewCaptureName,
            lightCapName: toonIntent.LightCaptureName,
            capturedSwizzles: toonIntent.CapturedRegisterSwizzles,
            dynamicCapChannels: null,
            exportCarries: carryChannels,
            importCarries: [],
            carryFloat4Count: carryFloat4Count,
            secondaryO1W: false);
        if (!albedoRes.Succeeded || albedoRes.Stage is null)
        {
            return new DxbcInlinePsLiftResult(false, $"toon_albedo lift failed: {albedoRes.FailureReason}", [], [], false, 0);
        }
        stages.Add(albedoRes.Stage);
        manifestUsesIni |= albedoRes.Stage.UsesIniParams;

        // Stage 2: toon_cel_shade (optional)
        if (blockB.Count > 0 && !string.IsNullOrEmpty(toonIntent.ShadeCaptureName))
        {
            var shadeSwz = string.IsNullOrEmpty(toonIntent.ShadeCaptureSwizzle)
                ? "x"
                : toonIntent.ShadeCaptureSwizzle![..1].ToLowerInvariant();
            var shadeRes = LiftSingleInlineStage(
                stageName: "toon_cel_shade",
                lines: blockB,
                declaredTexSlots: toonDecl,
                auxIndexBySlot: auxIndexBySlot,
                groupAuxList: groupAuxList,
                tempNames: toonTempSet,
                primaryCapName: toonIntent.ShadeCaptureName!,
                primaryCapSwz: shadeSwz,
                primaryIsOutputReg: false,
                primaryIsScalar: true,
                normalCapName: toonIntent.NormalCaptureName,
                viewCapName: toonIntent.ViewCaptureName,
                lightCapName: toonIntent.LightCaptureName,
                capturedSwizzles: toonIntent.CapturedRegisterSwizzles,
                dynamicCapChannels: null,
                exportCarries: [],
                importCarries: carryChannels,
                carryFloat4Count: 0,
                secondaryO1W: false);
            if (!shadeRes.Succeeded || shadeRes.Stage is null)
            {
                return new DxbcInlinePsLiftResult(false, $"toon_cel_shade lift failed: {shadeRes.FailureReason}", [], [], false, 0);
            }
            stages.Add(shadeRes.Stage);
            manifestUsesIni |= shadeRes.Stage.UsesIniParams;
        }

        // Stage 3: toon_paint (optional)
        if (blockC.Count > 0 && !string.IsNullOrEmpty(toonIntent.PaintCaptureName))
        {
            var dynCh = toonIntent.PaintChannelCaptureNames is { Count: 3 } pcs
                && !pcs[0].Equals("x", StringComparison.OrdinalIgnoreCase)
                ? new Dictionary<string, char>(StringComparer.OrdinalIgnoreCase)
                {
                    [pcs[0]] = 'x',
                    [pcs[1]] = 'y',
                    [pcs[2]] = 'z'
                }
                : null;
            var paintRes = LiftSingleInlineStage(
                stageName: "toon_paint",
                lines: blockC,
                declaredTexSlots: toonDecl,
                auxIndexBySlot: auxIndexBySlot,
                groupAuxList: groupAuxList,
                tempNames: toonTempSet,
                primaryCapName: toonIntent.PaintCaptureName!,
                primaryCapSwz: "xyz",
                primaryIsOutputReg: false,
                primaryIsScalar: false,
                normalCapName: toonIntent.NormalCaptureName,
                viewCapName: toonIntent.ViewCaptureName,
                lightCapName: toonIntent.LightCaptureName,
                capturedSwizzles: toonIntent.CapturedRegisterSwizzles,
                dynamicCapChannels: dynCh,
                exportCarries: [],
                importCarries: carryChannels,
                carryFloat4Count: 0,
                secondaryO1W: false);
            if (!paintRes.Succeeded || paintRes.Stage is null)
            {
                return new DxbcInlinePsLiftResult(false, $"toon_paint lift failed: {paintRes.FailureReason}", [], [], false, 0);
            }
            stages.Add(paintRes.Stage);
            manifestUsesIni |= paintRes.Stage.UsesIniParams;
        }

        // Stage 4: toon_rim (optional)
        if (rimIntent is not null && !string.IsNullOrEmpty(rimIntent.PrimaryTargetCaptureName))
        {
            var rimLines = SplitReplaceLines(rimIntent.ReplaceText ?? string.Empty);
            var rimRes = LiftSingleInlineStage(
                stageName: "toon_rim",
                lines: rimLines,
                declaredTexSlots: allDeclaredSlotsByIntent[rimIntent],
                auxIndexBySlot: auxIndexBySlot,
                groupAuxList: groupAuxList,
                tempNames: new HashSet<string>(rimIntent.TempNames ?? [], StringComparer.OrdinalIgnoreCase),
                primaryCapName: rimIntent.PrimaryTargetCaptureName!,
                primaryCapSwz: NormalizeTarget3(rimIntent.PrimaryTargetSwizzle),
                primaryIsOutputReg: false,
                primaryIsScalar: false,
                normalCapName: rimIntent.NormalCaptureName,
                viewCapName: rimIntent.ViewCaptureName,
                lightCapName: rimIntent.LightCaptureName,
                capturedSwizzles: rimIntent.CapturedRegisterSwizzles,
                dynamicCapChannels: null,
                exportCarries: [],
                importCarries: [],
                carryFloat4Count: 0,
                secondaryO1W: false);
            if (!rimRes.Succeeded || rimRes.Stage is null)
            {
                return new DxbcInlinePsLiftResult(false, $"toon_rim lift failed: {rimRes.FailureReason}", [], [], false, 0);
            }
            stages.Add(rimRes.Stage);
            manifestUsesIni |= rimRes.Stage.UsesIniParams;
        }

        // Stage 5: toon_mrt_o2w (optional)
        if (o2wIntent is not null)
        {
            var o2wLines = SplitReplaceLines(o2wIntent.ReplaceText ?? string.Empty);
            var o2wRes = LiftSingleInlineStage(
                stageName: "toon_mrt_o2w",
                lines: o2wLines,
                declaredTexSlots: allDeclaredSlotsByIntent[o2wIntent],
                auxIndexBySlot: auxIndexBySlot,
                groupAuxList: groupAuxList,
                tempNames: new HashSet<string>(o2wIntent.TempNames ?? [], StringComparer.OrdinalIgnoreCase),
                primaryCapName: "o2",
                primaryCapSwz: "w",
                primaryIsOutputReg: true,
                primaryIsScalar: true,
                normalCapName: null,
                viewCapName: null,
                lightCapName: null,
                capturedSwizzles: o2wIntent.CapturedRegisterSwizzles,
                dynamicCapChannels: null,
                exportCarries: [],
                importCarries: [],
                carryFloat4Count: 0,
                secondaryO1W: false);
            if (!o2wRes.Succeeded || o2wRes.Stage is null)
            {
                return new DxbcInlinePsLiftResult(false, $"toon_mrt_o2w lift failed: {o2wRes.FailureReason}", [], [], false, 0);
            }
            stages.Add(o2wRes.Stage);
            manifestUsesIni |= o2wRes.Stage.UsesIniParams;
        }

        return new DxbcInlinePsLiftResult(true, null, stages, groupAuxList, manifestUsesIni, carryFloat4Count);
    }

    /// <summary>
    /// Lifts an <see cref="ShaderRegexIntentKind.OutlineInlineInjection"/> intent into a canonical SM6 <c>ps_6_0</c>
    /// <c>outline_main</c> stage for <c>pb_inline_outline_&lt;G&gt;.dxilp</c>.
    /// </summary>
    public static DxbcInlinePsLiftResult TryLiftOutlineInlineStage(MatchedShaderRegexIntent outlineIntent)
    {
        if (outlineIntent.Kind != ShaderRegexIntentKind.OutlineInlineInjection
            || string.IsNullOrWhiteSpace(outlineIntent.ReplaceText)
            || string.IsNullOrWhiteSpace(outlineIntent.PrimaryTargetCaptureName))
        {
            return new DxbcInlinePsLiftResult(false, "Outline intent is missing ReplaceText or target capture.", [], [], false, 0);
        }

        var decl = CollectDeclaredTex2DSlots(outlineIntent);
        var auxSet = new SortedSet<int>();
        foreach (var sl in ScanReferencedTex2DSlots(outlineIntent.ReplaceText!, decl))
        {
            if (sl is < 70 or > 119)
            {
                return new DxbcInlinePsLiftResult(false, $"Outline texture slot t{sl} is outside inline aux SRV range t70..t119.", [], [], false, 0);
            }
            auxSet.Add(sl);
        }
        if (auxSet.Count > MaxInlineAuxSrvs)
        {
            return new DxbcInlinePsLiftResult(false, $"Outline references {auxSet.Count} aux textures (> {MaxInlineAuxSrvs} limit).", [], [], false, 0);
        }

        var auxList = auxSet.ToList();
        var auxMap = new Dictionary<int, int>();
        for (var i = 0; i < auxList.Count; i++) auxMap[auxList[i]] = i;

        var lines = SplitReplaceLines(outlineIntent.ReplaceText!);
        var res = LiftSingleInlineStage(
            stageName: "outline_main",
            lines: lines,
            declaredTexSlots: decl,
            auxIndexBySlot: auxMap,
            groupAuxList: auxList,
            tempNames: new HashSet<string>(outlineIntent.TempNames ?? [], StringComparer.OrdinalIgnoreCase),
            primaryCapName: outlineIntent.PrimaryTargetCaptureName!,
            primaryCapSwz: NormalizeTarget3(outlineIntent.PrimaryTargetSwizzle),
            primaryIsOutputReg: false,
            primaryIsScalar: false,
            normalCapName: null,
            viewCapName: null,
            lightCapName: null,
            capturedSwizzles: outlineIntent.CapturedRegisterSwizzles,
            dynamicCapChannels: null,
            exportCarries: [],
            importCarries: [],
            carryFloat4Count: 0,
            secondaryO1W: true);

        if (!res.Succeeded || res.Stage is null)
        {
            return new DxbcInlinePsLiftResult(false, $"outline_main lift failed: {res.FailureReason}", [], [], false, 0);
        }

        return new DxbcInlinePsLiftResult(true, null, [res.Stage], auxList, res.Stage.UsesIniParams, 0);
    }

    private sealed record SingleStageLiftResult(bool Succeeded, string? FailureReason, DxbcInlineStageHlsl? Stage);

    private static SingleStageLiftResult LiftSingleInlineStage(
        string stageName,
        List<string> lines,
        HashSet<int> declaredTexSlots,
        Dictionary<int, int> auxIndexBySlot,
        List<int> groupAuxList,
        HashSet<string> tempNames,
        string primaryCapName,
        string primaryCapSwz,
        bool primaryIsOutputReg,
        bool primaryIsScalar,
        string? normalCapName,
        string? viewCapName,
        string? lightCapName,
        IReadOnlyDictionary<string, string>? capturedSwizzles,
        Dictionary<string, char>? dynamicCapChannels,
        List<(string Var, char Comp)> exportCarries,
        List<(string Var, char Comp)> importCarries,
        int carryFloat4Count,
        bool secondaryO1W)
    {
        var bodySb = new StringBuilder();
        var indent = 1;
        var ifDepth = 0;
        var instCount = 0;
        var usedIniSlots = new SortedSet<int>();
        var usedAuxSlots = new SortedSet<int>();
        var discoveredTemps = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var writtenVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedOutputRegs = new SortedSet<int>();
        var capSwizzleMap = dynamicCapChannels is not null
            ? new Dictionary<string, char>(dynamicCapChannels, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, char>(StringComparer.OrdinalIgnoreCase);
        var hitNormal = false;
        var hitView = false;
        var hitLight = false;
        var wroteO0 = false;

        bool ParseDst(string raw, out string dstIdent, out string dstMask, out string? err)
        {
            var outM = InlineOutputRegRegex.Match(raw.Trim());
            if (outM.Success && int.TryParse(outM.Groups["idx"].Value, out var oIdx))
            {
                dstIdent = $"pb_o{oIdx}";
                dstMask = NormalizeSwizzle(outM.Groups["swz"].Value);
                usedOutputRegs.Add(oIdx);
                if (oIdx == 0) wroteO0 = true;
                err = null;
                return true;
            }
            return TryParseDestOperand(raw, primaryCapName, tempNames, discoveredTemps, writtenVars, capSwizzleMap, out dstIdent, out dstMask, out err);
        }

        void MarkDirHits(string operandText, bool hn, bool hv)
        {
            hitNormal |= hn;
            hitView |= hv;
            if (!string.IsNullOrEmpty(lightCapName) && TryExtractCapturedRegName(operandText, out var cn)
                && cn.Equals(lightCapName, StringComparison.OrdinalIgnoreCase))
            {
                hitLight = true;
            }
        }

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.EndsWith(@"\n", StringComparison.Ordinal))
            {
                line = line[..^2].Trim();
            }
            if (string.IsNullOrEmpty(line) || line.StartsWith(';') || CapturePlaceholderRegex.IsMatch(line))
            {
                continue;
            }

            var spaceIdx = line.IndexOfAny([' ', '\t']);
            var rawOp = spaceIdx >= 0 ? line[..spaceIdx] : line;
            var argPart = spaceIdx >= 0 ? line[(spaceIdx + 1)..].Trim() : string.Empty;
            var opLower = rawOp.ToLowerInvariant();

            if (opLower == "endif")
            {
                if (ifDepth <= 0) return new SingleStageLiftResult(false, "Unbalanced `endif`.", null);
                ifDepth--;
                indent--;
                AppendIndented(bodySb, indent, "}");
                continue;
            }
            if (opLower == "else")
            {
                if (ifDepth <= 0) return new SingleStageLiftResult(false, "Unbalanced `else`.", null);
                AppendIndented(bodySb, indent - 1, "} else {");
                continue;
            }

            var args = SplitOperands(argPart);
            if (opLower is "if_nz" or "if_z")
            {
                if (args.Count != 1) return new SingleStageLiftResult(false, $"Malformed `{rawOp}`: `{line}`", null);
                if (!TryFormatScalarExpr(args[0], primaryCapName, normalCapName, viewCapName, tempNames, discoveredTemps, capSwizzleMap, out var condExpr, out var hn, out var hv, out var err))
                {
                    return new SingleStageLiftResult(false, $"{rawOp}: {err}", null);
                }
                MarkDirHits(args[0], hn, hv);
                var test = opLower == "if_nz" ? $"pb_nz({condExpr})" : $"!pb_nz({condExpr})";
                AppendIndented(bodySb, indent, $"if ({test}) {{");
                ifDepth++;
                indent++;
                instCount++;
                continue;
            }

            var saturate = false;
            var baseOp = opLower;
            if (baseOp.EndsWith("_sat", StringComparison.Ordinal))
            {
                saturate = true;
                baseOp = baseOp[..^4];
            }

            if (LdTex1DOrBufRegex.IsMatch(baseOp))
            {
                if (args.Count < 3) return new SingleStageLiftResult(false, $"Malformed ld_indexable: `{line}`", null);
                if (!ParseDst(args[0], out var dstName, out var dstMask, out var dstErr))
                    return new SingleStageLiftResult(false, $"ld_indexable dst: {dstErr}", null);
                if (!TryParseFirstIntLiteral(args[1], out var idxSlot) || idxSlot < 0 || idxSlot > MaxIniParamsIndex)
                    return new SingleStageLiftResult(false, $"ld_indexable invalid/out-of-range index: `{args[1]}`", null);
                if (!TryParseTextureOperand(args[2], out var texSlot, out var texSwz) || texSlot != 120)
                    return new SingleStageLiftResult(false, $"ld_indexable unsupported slot: `{args[2]}`", null);
                usedIniSlots.Add(idxSlot);
                var rhs = ApplySwizzleByMask($"pb_ini[{idxSlot}]", texSwz, dstMask);
                EmitAssign(bodySb, indent, dstName, dstMask, rhs, saturate);
                instCount++;
                continue;
            }

            var sampleM = InlineSampleKindRegex.Match(baseOp);
            if (sampleM.Success)
            {
                if (args.Count < 4) return new SingleStageLiftResult(false, $"Malformed sample op: `{line}`", null);
                if (!ParseDst(args[0], out var dstName, out var dstMask, out var dstErr))
                    return new SingleStageLiftResult(false, $"sample dst: {dstErr}", null);
                if (!TryFormatVectorExpr(args[1], [0, 1], primaryCapName, normalCapName, viewCapName, tempNames, discoveredTemps, capSwizzleMap, out var uvExpr, out var uvHn, out var uvHv, out var uvErr))
                    return new SingleStageLiftResult(false, $"sample uv: {uvErr}", null);
                MarkDirHits(args[1], uvHn, uvHv);
                if (!TryParseTextureOperand(args[2], out var texSlot, out var texSwz)
                    || !declaredTexSlots.Contains(texSlot)
                    || !auxIndexBySlot.TryGetValue(texSlot, out var auxIdx))
                    return new SingleStageLiftResult(false, $"sample undeclared/unmapped slot: `{args[2]}`", null);
                usedAuxSlots.Add(texSlot);

                var sKind = sampleM.Groups["kind"].Value.ToLowerInvariant();
                string sampleCall;
                if (sKind == "l" && args.Count >= 5)
                {
                    if (!TryFormatScalarExpr(args[4], primaryCapName, normalCapName, viewCapName, tempNames, discoveredTemps, capSwizzleMap, out var lodExpr, out var lHn, out var lHv, out var lErr))
                        return new SingleStageLiftResult(false, $"sample_l lod: {lErr}", null);
                    MarkDirHits(args[4], lHn, lHv);
                    sampleCall = $"pb_aux{auxIdx}.SampleLevel(pb_s0, {uvExpr}, {lodExpr})";
                }
                else if (sKind == "b" && args.Count >= 5)
                {
                    if (!TryFormatScalarExpr(args[4], primaryCapName, normalCapName, viewCapName, tempNames, discoveredTemps, capSwizzleMap, out var biasExpr, out var bHn, out var bHv, out var bErr))
                        return new SingleStageLiftResult(false, $"sample_b bias: {bErr}", null);
                    MarkDirHits(args[4], bHn, bHv);
                    sampleCall = $"pb_aux{auxIdx}.SampleBias(pb_s0, {uvExpr}, {biasExpr})";
                }
                else if (sKind == "d" && args.Count >= 6)
                {
                    string? dyErr = null;
                    if (!TryFormatVectorExpr(args[4], [0, 1], primaryCapName, normalCapName, viewCapName, tempNames, discoveredTemps, capSwizzleMap, out var ddxExpr, out var dxHn, out var dxHv, out var dxErr)
                        || !TryFormatVectorExpr(args[5], [0, 1], primaryCapName, normalCapName, viewCapName, tempNames, discoveredTemps, capSwizzleMap, out var ddyExpr, out var dyHn, out var dyHv, out dyErr))
                        return new SingleStageLiftResult(false, $"sample_d grads: {dxErr ?? dyErr}", null);
                    MarkDirHits(args[4], dxHn, dxHv);
                    MarkDirHits(args[5], dyHn, dyHv);
                    sampleCall = $"pb_aux{auxIdx}.SampleGrad(pb_s0, {uvExpr}, {ddxExpr}, {ddyExpr})";
                }
                else
                {
                    // Avoid gradient-in-branch DXC error X3595 by lowering bare `sample` inside branches to SampleLevel(0).
                    sampleCall = ifDepth > 0
                        ? $"pb_aux{auxIdx}.SampleLevel(pb_s0, {uvExpr}, 0.0f)"
                        : $"pb_aux{auxIdx}.Sample(pb_s0, {uvExpr})";
                }

                var rhs = ApplySwizzleByMask(sampleCall, texSwz, dstMask);
                EmitAssign(bodySb, indent, dstName, dstMask, rhs, saturate);
                instCount++;
                continue;
            }

            if (baseOp is "deriv_rtx_coarse" or "deriv_rtx_fine" or "deriv_rtx"
                or "deriv_rty_coarse" or "deriv_rty_fine" or "deriv_rty")
            {
                if (args.Count != 2) return new SingleStageLiftResult(false, $"Malformed deriv op: `{line}`", null);
                if (!ParseDst(args[0], out var dstName, out var dstMask, out var dstErr))
                    return new SingleStageLiftResult(false, $"deriv dst: {dstErr}", null);
                var slotIndices = MaskToSlotIndices(dstMask);
                if (!TryFormatVectorExpr(args[1], slotIndices, primaryCapName, normalCapName, viewCapName, tempNames, discoveredTemps, capSwizzleMap, out var srcExpr, out var hn, out var hv, out var sErr))
                    return new SingleStageLiftResult(false, $"deriv src: {sErr}", null);
                MarkDirHits(args[1], hn, hv);
                var derivFn = baseOp.StartsWith("deriv_rtx", StringComparison.Ordinal) ? "ddx_coarse" : "ddy_coarse";
                EmitAssign(bodySb, indent, dstName, dstMask, $"{derivFn}({srcExpr})", saturate);
                instCount++;
                continue;
            }

            if (baseOp is "dp2" or "dp3" or "dp4")
            {
                int[] dotIndices = baseOp == "dp2" ? [0, 1] : (baseOp == "dp3" ? [0, 1, 2] : [0, 1, 2, 3]);
                if (args.Count != 3) return new SingleStageLiftResult(false, $"Malformed {baseOp}: `{line}`", null);
                if (!ParseDst(args[0], out var dstName, out var dstMask, out var dstErr))
                    return new SingleStageLiftResult(false, $"{baseOp} dst: {dstErr}", null);
                string? bErr = null;
                if (!TryFormatVectorExpr(args[1], dotIndices, primaryCapName, normalCapName, viewCapName, tempNames, discoveredTemps, capSwizzleMap, out var aExpr, out var hna, out var hva, out var aErr)
                    || !TryFormatVectorExpr(args[2], dotIndices, primaryCapName, normalCapName, viewCapName, tempNames, discoveredTemps, capSwizzleMap, out var bExpr, out var hnb, out var hvb, out bErr))
                    return new SingleStageLiftResult(false, $"{baseOp} src: {aErr ?? bErr}", null);
                MarkDirHits(args[1], hna, hva);
                MarkDirHits(args[2], hnb, hvb);
                var dotExpr = $"dot({aExpr}, {bExpr})";
                var finalRhs = dstMask.Length == 1 ? dotExpr : $"(float{dstMask.Length})({dotExpr})";
                EmitAssign(bodySb, indent, dstName, dstMask, finalRhs, saturate);
                instCount++;
                continue;
            }

            // General component-wise op (including output register destinations like `mov o2.w, l(0.0)`).
            var outDstM = InlineOutputRegRegex.Match(args.Count > 0 ? args[0].Trim() : string.Empty);
            string cDstName;
            string cDstMask;
            string cRhs;
            bool cHn;
            bool cHv;
            string? cErr;
            if (outDstM.Success && int.TryParse(outDstM.Groups["idx"].Value, out var oDstIdx))
            {
                // Temporarily substitute destination with a dummy temp identifier when reusing TryLiftComponentWiseOp.
                var syntheticArgs = new List<string>(args);
                syntheticArgs[0] = "r999." + outDstM.Groups["swz"].Value;
                if (!TryLiftComponentWiseOp(
                        baseOp,
                        syntheticArgs,
                        primaryCapName,
                        normalCapName,
                        viewCapName,
                        tempNames,
                        new SortedSet<string>(StringComparer.OrdinalIgnoreCase),
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                        capSwizzleMap,
                        out _,
                        out cDstMask,
                        out cRhs,
                        out cHn,
                        out cHv,
                        out cErr))
                {
                    return new SingleStageLiftResult(false, $"Unsupported/invalid DXBC op `{rawOp}` at `{line}`: {cErr}", null);
                }
                cDstName = $"pb_o{oDstIdx}";
                usedOutputRegs.Add(oDstIdx);
                if (oDstIdx == 0) wroteO0 = true;
            }
            else
            {
                if (!TryLiftComponentWiseOp(
                        baseOp,
                        args,
                        primaryCapName,
                        normalCapName,
                        viewCapName,
                        tempNames,
                        discoveredTemps,
                        writtenVars,
                        capSwizzleMap,
                        out cDstName,
                        out cDstMask,
                        out cRhs,
                        out cHn,
                        out cHv,
                        out cErr))
                {
                    return new SingleStageLiftResult(false, $"Unsupported/invalid DXBC op `{rawOp}` at `{line}`: {cErr}", null);
                }
            }

            for (var ai = 1; ai < args.Count; ai++)
            {
                MarkDirHits(args[ai], cHn && ai == 1, cHv && ai == 1);
            }
            EmitAssign(bodySb, indent, cDstName, cDstMask, cRhs, saturate);
            instCount++;
        }

        if (ifDepth != 0)
        {
            return new SingleStageLiftResult(false, $"Unclosed `if` block(s) (depth={ifDepth}).", null);
        }

        if (instCount == 0)
        {
            return new SingleStageLiftResult(false, "No liftable instructions in stage.", null);
        }

        // Assemble canonical PB_DXIL_INLINE_V2 HLSL.
        var sb = new StringBuilder();
        sb.AppendLine($"// Auto-lifted by Project Bunny Converter V4 (PB_DXIL_INLINE_V2 stage: {stageName})");
        if (usedIniSlots.Count > 0)
        {
            sb.AppendLine("cbuffer PbIniParams : register(b0, space120) { float4 pb_ini[512]; };");
        }
        foreach (var texSlot in usedAuxSlots)
        {
            var idx = auxIndexBySlot[texSlot];
            sb.AppendLine($"Texture2D<float4> pb_aux{idx} : register(t{idx}, space120);");
        }
        if (usedAuxSlots.Count > 0)
        {
            sb.AppendLine("SamplerState pb_s0 : register(s0, space0);");
        }
        sb.AppendLine();
        sb.AppendLine("struct PbStageIn {");
        sb.AppendLine("    float4 uv01   : TEXCOORD0;");
        sb.AppendLine("    float4 norm   : TEXCOORD1;");
        sb.AppendLine("    float4 view   : TEXCOORD2;");
        sb.AppendLine("    float4 light  : TEXCOORD3;");
        sb.AppendLine("    float4 val0   : TEXCOORD4;");
        sb.AppendLine("    float4 carry0 : TEXCOORD5;");
        sb.AppendLine("    float4 carry1 : TEXCOORD6;");
        sb.AppendLine("    float4 carry2 : TEXCOORD7;");
        sb.AppendLine("};");
        sb.AppendLine();
        sb.AppendLine("struct PbStageOut {");
        sb.AppendLine("    float4 out0   : SV_Target0;");
        for (var ci = 0; ci < carryFloat4Count; ci++)
        {
            sb.AppendLine($"    float4 carry{ci} : SV_Target{ci + 1};");
        }
        sb.AppendLine("};");
        sb.AppendLine();
        EmitInlineBitwiseHelpers(sb);
        sb.AppendLine();
        sb.AppendLine("PbStageOut main(PbStageIn input)");
        sb.AppendLine("{");
        sb.AppendLine("    float4 v0 = float4(input.uv01.xy, 0.0f, 0.0f);");
        sb.AppendLine("    float4 v1 = float4(input.uv01.zw, 0.0f, 0.0f);");

        var declaredIdents = new HashSet<string>(StringComparer.Ordinal);
        void EnsureDecl(string ident, string initExpr = "float4(0.0f, 0.0f, 0.0f, 0.0f)")
        {
            if (declaredIdents.Add(ident))
            {
                sb.AppendLine($"    float4 {ident} = {initExpr};");
            }
        }

        if (primaryIsOutputReg)
        {
            EnsureDecl("pb_o2", "float4(0.0f, 0.0f, 0.0f, input.val0.x)");
        }
        else
        {
            var pIdent = ToRegIdent(primaryCapName);
            EnsureDecl(pIdent);
            if (primaryIsScalar)
            {
                sb.AppendLine($"    {pIdent}.{primaryCapSwz[0]} = input.val0.x;");
            }
            else if (dynamicCapChannels is not null && dynamicCapChannels.Count == 3)
            {
                var orderedDyn = dynamicCapChannels.Values.ToList();
                sb.AppendLine($"    {pIdent}.{orderedDyn[0]} = input.val0.x;");
                sb.AppendLine($"    {pIdent}.{orderedDyn[1]} = input.val0.y;");
                sb.AppendLine($"    {pIdent}.{orderedDyn[2]} = input.val0.z;");
            }
            else
            {
                var pSwz = NormalizeTarget3(primaryCapSwz);
                sb.AppendLine($"    {pIdent}.{pSwz} = input.val0.xyz;");
            }
        }

        if (secondaryO1W)
        {
            EnsureDecl("pb_o1", "float4(0.0f, 0.0f, 0.0f, input.val0.w)");
            if (wroteO0)
            {
                EnsureDecl("pb_o0", "float4(input.val0.xyz, 1.0f)");
            }
        }

        foreach (var oIdx in usedOutputRegs)
        {
            EnsureDecl($"pb_o{oIdx}");
        }

        void EmitDirectionCaptureInit(string? capName, string inputField)
        {
            if (string.IsNullOrEmpty(capName)) return;
            var ident = ToRegIdent(capName!);
            EnsureDecl(ident);
            var swz = capturedSwizzles is not null && capturedSwizzles.TryGetValue(capName!, out var s) && s.Length >= 3
                ? NormalizeTarget3(s)
                : "xyz";
            sb.AppendLine($"    {ident}.{swz} = input.{inputField}.xyz;");
        }

        EmitDirectionCaptureInit(normalCapName, "norm");
        EmitDirectionCaptureInit(viewCapName, "view");
        EmitDirectionCaptureInit(lightCapName, "light");

        foreach (var t in tempNames.Union(discoveredTemps, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            EnsureDecl(ToRegIdent(t));
        }
        foreach (var (vName, _) in importCarries)
        {
            EnsureDecl(ToRegIdent(vName));
        }
        foreach (var (vName, _) in exportCarries)
        {
            EnsureDecl(ToRegIdent(vName));
        }

        // Unpack cross-stage carriers into temp register channels for toon_cel_shade / toon_paint.
        for (var i = 0; i < importCarries.Count; i++)
        {
            var (vName, comp) = importCarries[i];
            var ci = i / 4;
            var cc = "xyzw"[i % 4];
            sb.AppendLine($"    {ToRegIdent(vName)}.{comp} = input.carry{ci}.{cc};");
        }

        sb.Append(bodySb);
        sb.AppendLine("    PbStageOut o = (PbStageOut)0;");
        if (stageName == "toon_albedo")
        {
            var pIdent = ToRegIdent(primaryCapName);
            sb.AppendLine($"    o.out0 = float4({pIdent}.{NormalizeTarget3(primaryCapSwz)}, 1.0f);");
        }
        else if (stageName == "toon_cel_shade")
        {
            var pIdent = ToRegIdent(primaryCapName);
            sb.AppendLine($"    o.out0 = float4({pIdent}.{primaryCapSwz[0]}, 0.0f, 0.0f, 0.0f);");
        }
        else if (stageName == "toon_paint")
        {
            var pIdent = ToRegIdent(primaryCapName);
            if (dynamicCapChannels is not null && dynamicCapChannels.Count == 3)
            {
                var orderedDyn = dynamicCapChannels.Values.ToList();
                sb.AppendLine($"    o.out0 = float4({pIdent}.{orderedDyn[0]}, {pIdent}.{orderedDyn[1]}, {pIdent}.{orderedDyn[2]}, 0.0f);");
            }
            else
            {
                sb.AppendLine($"    o.out0 = float4({pIdent}.{NormalizeTarget3(primaryCapSwz)}, 0.0f);");
            }
        }
        else if (stageName == "toon_rim")
        {
            var pIdent = ToRegIdent(primaryCapName);
            sb.AppendLine($"    o.out0 = float4({pIdent}.{NormalizeTarget3(primaryCapSwz)}, 0.0f);");
        }
        else if (stageName == "toon_mrt_o2w")
        {
            sb.AppendLine("    o.out0 = float4(pb_o2.w, 0.0f, 0.0f, 0.0f);");
        }
        else // outline_main
        {
            var rgbSrc = wroteO0 ? "pb_o0.xyz" : $"{ToRegIdent(primaryCapName)}.{NormalizeTarget3(primaryCapSwz)}";
            sb.AppendLine($"    o.out0 = float4({rgbSrc}, pb_o1.w);");
        }

        for (var i = 0; i < exportCarries.Count; i++)
        {
            var (vName, comp) = exportCarries[i];
            var ci = i / 4;
            var cc = "xyzw"[i % 4];
            sb.AppendLine($"    o.carry{ci}.{cc} = {ToRegIdent(vName)}.{comp};");
        }

        sb.AppendLine("    return o;");
        sb.AppendLine("}");

        return new SingleStageLiftResult(
            true,
            null,
            new DxbcInlineStageHlsl(
                StageName: stageName,
                HlslSource: sb.ToString(),
                ReferencedAuxTexSlots: usedAuxSlots.ToList(),
                ReferencedIniParamSlots: usedIniSlots.ToList(),
                UsesIniParams: usedIniSlots.Count > 0,
                UsesLight: hitLight,
                UsesNormal: hitNormal,
                UsesView: hitView,
                LiftedInstructionCount: instCount));
    }

    private static void EmitInlineBitwiseHelpers(StringBuilder sb)
    {
        sb.AppendLine("bool pb_nz(float x) { return (asuint(x) & 0x7fffffffu) != 0u; }");
        sb.AppendLine("float pb_b2f(bool b) { return b ? asfloat(0xffffffffu) : 0.0f; }");
        sb.AppendLine("float pb_movc(float c, float a, float b) { return pb_nz(c) ? a : b; }");
        sb.AppendLine("float2 pb_movc(float2 c, float2 a, float2 b) { return float2(pb_movc(c.x, a.x, b.x), pb_movc(c.y, a.y, b.y)); }");
        sb.AppendLine("float3 pb_movc(float3 c, float3 a, float3 b) { return float3(pb_movc(c.x, a.x, b.x), pb_movc(c.y, a.y, b.y), pb_movc(c.z, a.z, b.z)); }");
        sb.AppendLine("float4 pb_movc(float4 c, float4 a, float4 b) { return float4(pb_movc(c.x, a.x, b.x), pb_movc(c.y, a.y, b.y), pb_movc(c.z, a.z, b.z), pb_movc(c.w, a.w, b.w)); }");
        sb.AppendLine("float pb_and(float a, float b) { return asfloat(asuint(a) & asuint(b)); }");
        sb.AppendLine("float2 pb_and(float2 a, float2 b) { return asfloat(asuint(a) & asuint(b)); }");
        sb.AppendLine("float3 pb_and(float3 a, float3 b) { return asfloat(asuint(a) & asuint(b)); }");
        sb.AppendLine("float4 pb_and(float4 a, float4 b) { return asfloat(asuint(a) & asuint(b)); }");
        sb.AppendLine("float pb_or(float a, float b) { return asfloat(asuint(a) | asuint(b)); }");
        sb.AppendLine("float2 pb_or(float2 a, float2 b) { return asfloat(asuint(a) | asuint(b)); }");
        sb.AppendLine("float3 pb_or(float3 a, float3 b) { return asfloat(asuint(a) | asuint(b)); }");
        sb.AppendLine("float4 pb_or(float4 a, float4 b) { return asfloat(asuint(a) | asuint(b)); }");
        sb.AppendLine("float pb_xor(float a, float b) { return asfloat(asuint(a) ^ asuint(b)); }");
        sb.AppendLine("float2 pb_xor(float2 a, float2 b) { return asfloat(asuint(a) ^ asuint(b)); }");
        sb.AppendLine("float3 pb_xor(float3 a, float3 b) { return asfloat(asuint(a) ^ asuint(b)); }");
        sb.AppendLine("float4 pb_xor(float4 a, float4 b) { return asfloat(asuint(a) ^ asuint(b)); }");
        sb.AppendLine("float pb_not(float a) { return asfloat(~asuint(a)); }");
        sb.AppendLine("float2 pb_not(float2 a) { return asfloat(~asuint(a)); }");
        sb.AppendLine("float3 pb_not(float3 a) { return asfloat(~asuint(a)); }");
        sb.AppendLine("float4 pb_not(float4 a) { return asfloat(~asuint(a)); }");
        sb.AppendLine("float pb_cmp_lt(float a, float b) { return pb_b2f(a < b); }");
        sb.AppendLine("float2 pb_cmp_lt(float2 a, float2 b) { return float2(pb_b2f(a.x < b.x), pb_b2f(a.y < b.y)); }");
        sb.AppendLine("float3 pb_cmp_lt(float3 a, float3 b) { return float3(pb_b2f(a.x < b.x), pb_b2f(a.y < b.y), pb_b2f(a.z < b.z)); }");
        sb.AppendLine("float4 pb_cmp_lt(float4 a, float4 b) { return float4(pb_b2f(a.x < b.x), pb_b2f(a.y < b.y), pb_b2f(a.z < b.z), pb_b2f(a.w < b.w)); }");
        sb.AppendLine("float pb_cmp_le(float a, float b) { return pb_b2f(a <= b); }");
        sb.AppendLine("float2 pb_cmp_le(float2 a, float2 b) { return float2(pb_b2f(a.x <= b.x), pb_b2f(a.y <= b.y)); }");
        sb.AppendLine("float3 pb_cmp_le(float3 a, float3 b) { return float3(pb_b2f(a.x <= b.x), pb_b2f(a.y <= b.y), pb_b2f(a.z <= b.z)); }");
        sb.AppendLine("float4 pb_cmp_le(float4 a, float4 b) { return float4(pb_b2f(a.x <= b.x), pb_b2f(a.y <= b.y), pb_b2f(a.z <= b.z), pb_b2f(a.w <= b.w)); }");
        sb.AppendLine("float pb_cmp_ge(float a, float b) { return pb_b2f(a >= b); }");
        sb.AppendLine("float2 pb_cmp_ge(float2 a, float2 b) { return float2(pb_b2f(a.x >= b.x), pb_b2f(a.y >= b.y)); }");
        sb.AppendLine("float3 pb_cmp_ge(float3 a, float3 b) { return float3(pb_b2f(a.x >= b.x), pb_b2f(a.y >= b.y), pb_b2f(a.z >= b.z)); }");
        sb.AppendLine("float4 pb_cmp_ge(float4 a, float4 b) { return float4(pb_b2f(a.x >= b.x), pb_b2f(a.y >= b.y), pb_b2f(a.z >= b.z), pb_b2f(a.w >= b.w)); }");
        sb.AppendLine("float pb_cmp_gt(float a, float b) { return pb_b2f(a > b); }");
        sb.AppendLine("float2 pb_cmp_gt(float2 a, float2 b) { return float2(pb_b2f(a.x > b.x), pb_b2f(a.y > b.y)); }");
        sb.AppendLine("float3 pb_cmp_gt(float3 a, float3 b) { return float3(pb_b2f(a.x > b.x), pb_b2f(a.y > b.y), pb_b2f(a.z > b.z)); }");
        sb.AppendLine("float4 pb_cmp_gt(float4 a, float4 b) { return float4(pb_b2f(a.x > b.x), pb_b2f(a.y > b.y), pb_b2f(a.z > b.z), pb_b2f(a.w > b.w)); }");
        sb.AppendLine("float pb_cmp_eq(float a, float b) { return pb_b2f(a == b); }");
        sb.AppendLine("float2 pb_cmp_eq(float2 a, float2 b) { return float2(pb_b2f(a.x == b.x), pb_b2f(a.y == b.y)); }");
        sb.AppendLine("float3 pb_cmp_eq(float3 a, float3 b) { return float3(pb_b2f(a.x == b.x), pb_b2f(a.y == b.y), pb_b2f(a.z == b.z)); }");
        sb.AppendLine("float4 pb_cmp_eq(float4 a, float4 b) { return float4(pb_b2f(a.x == b.x), pb_b2f(a.y == b.y), pb_b2f(a.z == b.z), pb_b2f(a.w == b.w)); }");
        sb.AppendLine("float pb_cmp_ne(float a, float b) { return pb_b2f(a != b); }");
        sb.AppendLine("float2 pb_cmp_ne(float2 a, float2 b) { return float2(pb_b2f(a.x != b.x), pb_b2f(a.y != b.y)); }");
        sb.AppendLine("float3 pb_cmp_ne(float3 a, float3 b) { return float3(pb_b2f(a.x != b.x), pb_b2f(a.y != b.y), pb_b2f(a.z != b.z)); }");
        sb.AppendLine("float4 pb_cmp_ne(float4 a, float4 b) { return float4(pb_b2f(a.x != b.x), pb_b2f(a.y != b.y), pb_b2f(a.z != b.z), pb_b2f(a.w != b.w)); }");
    }

    private static (List<string> BlockA, List<string> BlockB, List<string> BlockC) SplitToonReplaceBlocks(MatchedShaderRegexIntent intent)
    {
        var a = new List<string>();
        var b = new List<string>();
        var c = new List<string>();
        var rawLines = SplitReplaceLines(intent.ReplaceText ?? string.Empty);

        var stage = 0; // 0 = A (toon_albedo), 1 = B (toon_cel_shade), 2 = C (toon_paint)
        var albedoWritten = false;
        var albedoToken = "${" + intent.AlbedoCaptureName + "}.";

        foreach (var raw in rawLines)
        {
            var line = raw.Trim();
            if (line.EndsWith(@"\n", StringComparison.Ordinal)) line = line[..^2].Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith(';')) continue;

            var phM = CapturePlaceholderRegex.Match(line);
            if (phM.Success)
            {
                if (albedoWritten)
                {
                    var mName = phM.Groups["name"].Value;
                    if (mName.Equals("tone", StringComparison.OrdinalIgnoreCase)) stage = 2;
                    else if (mName.Equals("ramp", StringComparison.OrdinalIgnoreCase)) stage = 1;
                    else if (stage == 0) stage = 1;
                    else if (stage == 1) stage = 2;
                }
                continue;
            }

            if (stage == 0)
            {
                a.Add(line);
                if (line.Contains(albedoToken, StringComparison.OrdinalIgnoreCase) && !line.StartsWith("if_", StringComparison.OrdinalIgnoreCase))
                {
                    var sp = line.IndexOfAny([' ', '\t']);
                    if (sp > 0 && line[(sp + 1)..].TrimStart().StartsWith(albedoToken, StringComparison.OrdinalIgnoreCase))
                    {
                        albedoWritten = true;
                    }
                }
            }
            else if (stage == 1)
            {
                b.Add(line);
            }
            else
            {
                c.Add(line);
            }
        }

        // If a shader had only one post-albedo marker writing PaintCaptureName (no ShadeCaptureName), route it to Block C.
        if (b.Count > 0 && c.Count == 0
            && string.IsNullOrEmpty(intent.ShadeCaptureName)
            && !string.IsNullOrEmpty(intent.PaintCaptureName))
        {
            c.AddRange(b);
            b.Clear();
        }

        return (a, b, c);
    }

    private static List<string> SplitReplaceLines(string replaceText) =>
        replaceText.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .ToList();

    private static HashSet<int> CollectDeclaredTex2DSlots(MatchedShaderRegexIntent intent)
    {
        var set = new HashSet<int>();
        if (!string.IsNullOrWhiteSpace(intent.InsertDeclarationsText))
        {
            foreach (Match m in DclTex2DSlotRegex.Matches(intent.InsertDeclarationsText))
            {
                if (int.TryParse(m.Groups["slot"].Value, out var sl) && sl is >= 1 and <= 119)
                {
                    set.Add(sl);
                }
            }
        }
        foreach (var sl in intent.DeclaredHighSrvSlots)
        {
            if (sl is >= 1 and <= 119) set.Add(sl);
        }
        return set;
    }

    private static HashSet<int> ScanReferencedTex2DSlots(string replaceText, HashSet<int> declaredSlots)
    {
        var used = new HashSet<int>();
        foreach (var raw in SplitReplaceLines(replaceText))
        {
            var line = raw.Trim();
            if (line.EndsWith(@"\n", StringComparison.Ordinal)) line = line[..^2].Trim();
            var sp = line.IndexOfAny([' ', '\t']);
            if (sp <= 0) continue;
            var op = line[..sp];
            if (!InlineSampleKindRegex.IsMatch(op)) continue;
            var args = SplitOperands(line[(sp + 1)..]);
            if (args.Count >= 3 && TryParseTextureOperand(args[2], out var sl, out _) && declaredSlots.Contains(sl))
            {
                used.Add(sl);
            }
        }
        return used;
    }

    private static HashSet<(string Var, char Comp)> CollectWrittenChannels(List<string> lines, HashSet<string> reservedVars)
    {
        var written = new HashSet<(string Var, char Comp)>(ChannelTupleComparer.Instance);
        foreach (var line in lines)
        {
            var sp = line.IndexOfAny([' ', '\t']);
            if (sp <= 0) continue;
            var op = line[..sp].ToLowerInvariant();
            if (op is "if_nz" or "if_z" or "else" or "endif") continue;
            var args = SplitOperands(line[(sp + 1)..]);
            if (args.Count == 0) continue;
            if (!TryExtractRegAndMask(args[0], out var vName, out var mask)) continue;
            if (reservedVars.Contains(vName)) continue;
            foreach (var ch in NormalizeSwizzle(mask))
            {
                written.Add((vName, ch));
            }
        }
        return written;
    }

    private static HashSet<(string Var, char Comp)> CollectLiveInChannels(List<string> lines, HashSet<string> reservedVars)
    {
        var liveIn = new HashSet<(string Var, char Comp)>(ChannelTupleComparer.Instance);
        var definiteStack = new Stack<HashSet<(string Var, char Comp)>>();
        var branchSavedStack = new Stack<(HashSet<(string Var, char Comp)> Before, HashSet<(string Var, char Comp)>? TrueEnd)>();
        var definitelyWritten = new HashSet<(string Var, char Comp)>(ChannelTupleComparer.Instance);

        void RecordReadOperand(string op, int[] slotIndices)
        {
            var m = OperandRegRegex.Match(op.Trim());
            if (!m.Success) return;
            var reg = m.Groups["reg"].Value;
            string vName;
            if (reg.StartsWith("${", StringComparison.Ordinal) && reg.EndsWith('}')) vName = reg[2..^1];
            else if (reg.StartsWith('r') || reg.StartsWith('R')) vName = reg.ToLowerInvariant();
            else return;
            if (reservedVars.Contains(vName)) return;
            if (m.Groups["capSwz"].Success) return;
            var swz = m.Groups["swz"].Success ? NormalizeSwizzle(m.Groups["swz"].Value) : "xyzw";
            foreach (var sIdx in slotIndices)
            {
                var ch = swz.Length == 1 ? swz[0] : swz[Math.Min(sIdx, swz.Length - 1)];
                var key = (vName, ch);
                if (!definitelyWritten.Contains(key))
                {
                    liveIn.Add(key);
                }
            }
        }

        foreach (var line in lines)
        {
            var sp = line.IndexOfAny([' ', '\t']);
            var op = (sp > 0 ? line[..sp] : line).ToLowerInvariant();
            var args = sp > 0 ? SplitOperands(line[(sp + 1)..]) : [];

            if (op is "if_nz" or "if_z")
            {
                if (args.Count >= 1) RecordReadOperand(args[0], [0]);
                branchSavedStack.Push((new HashSet<(string Var, char Comp)>(definitelyWritten, ChannelTupleComparer.Instance), null));
                continue;
            }
            if (op == "else" && branchSavedStack.Count > 0)
            {
                var (before, _) = branchSavedStack.Pop();
                branchSavedStack.Push((before, new HashSet<(string Var, char Comp)>(definitelyWritten, ChannelTupleComparer.Instance)));
                definitelyWritten = new HashSet<(string Var, char Comp)>(before, ChannelTupleComparer.Instance);
                continue;
            }
            if (op == "endif" && branchSavedStack.Count > 0)
            {
                var (before, trueEnd) = branchSavedStack.Pop();
                if (trueEnd is null)
                {
                    definitelyWritten = before;
                }
                else
                {
                    definitelyWritten.IntersectWith(trueEnd);
                }
                continue;
            }

            if (args.Count == 0) continue;
            var baseOp = op.EndsWith("_sat", StringComparison.Ordinal) ? op[..^4] : op;
            var dstMask = "xyzw";
            string? dstVar = null;
            if (TryExtractRegAndMask(args[0], out var dv, out var dm))
            {
                dstVar = dv;
                dstMask = NormalizeSwizzle(dm);
            }

            var readSlots = baseOp switch
            {
                "dp2" => [0, 1],
                "dp3" => [0, 1, 2],
                "dp4" => [0, 1, 2, 3],
                _ => MaskToSlotIndices(dstMask)
            };

            if (InlineSampleKindRegex.IsMatch(baseOp))
            {
                if (args.Count >= 2) RecordReadOperand(args[1], [0, 1]);
                for (var ai = 4; ai < args.Count; ai++) RecordReadOperand(args[ai], ai <= 4 ? [0] : [0, 1]);
            }
            else if (!LdTex1DOrBufRegex.IsMatch(baseOp))
            {
                for (var ai = 1; ai < args.Count; ai++) RecordReadOperand(args[ai], readSlots);
            }

            if (dstVar is not null && !reservedVars.Contains(dstVar))
            {
                foreach (var ch in dstMask) definitelyWritten.Add((dstVar, ch));
            }
        }

        _ = definiteStack;
        return liveIn;
    }

    private static bool TryExtractRegAndMask(string raw, out string varName, out string mask)
    {
        varName = string.Empty;
        mask = "xyzw";
        var m = OperandRegRegex.Match(raw.Trim());
        if (!m.Success || m.Groups["neg"].Success || m.Groups["abs"].Success) return false;
        var reg = m.Groups["reg"].Value;
        if (reg.StartsWith("${", StringComparison.Ordinal) && reg.EndsWith('}')) varName = reg[2..^1];
        else if (reg.StartsWith('r') || reg.StartsWith('R')) varName = reg.ToLowerInvariant();
        else return false;
        if (m.Groups["capSwz"].Success) return false;
        mask = m.Groups["swz"].Success ? m.Groups["swz"].Value : "xyzw";
        return true;
    }

    private static string NormalizeTarget3(string? rawSwz)
    {
        if (string.IsNullOrWhiteSpace(rawSwz)) return "xyz";
        var norm = NormalizeSwizzle(rawSwz);
        return norm.Length >= 3 ? norm[..3] : "xyz";
    }

    private static int CompOrder(char c) => c switch
    {
        'x' => 0,
        'y' => 1,
        'z' => 2,
        _ => 3
    };

    private sealed class ChannelTupleComparer : IEqualityComparer<(string Var, char Comp)>
    {
        public static readonly ChannelTupleComparer Instance = new();

        public bool Equals((string Var, char Comp) x, (string Var, char Comp) y) =>
            x.Comp == y.Comp && string.Equals(x.Var, y.Var, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Var, char Comp) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Var), obj.Comp);
    }
}
