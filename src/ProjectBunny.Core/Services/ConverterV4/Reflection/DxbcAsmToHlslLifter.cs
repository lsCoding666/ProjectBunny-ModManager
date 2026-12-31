using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.ConverterV4.Contracts;

namespace ProjectBunny.Core.Services.ConverterV4.Reflection;

internal sealed record DxbcPostAlbedoCelSoften(float BaseValue, float NdlScale);

internal sealed record DxbcPostAlbedoPaintBlend(float BlendWeight, float BaseScale, float NdlScale);

internal sealed record DxbcAlbedoLiftResult(
    bool Succeeded,
    string? ComputeHlslSource,
    string? FailureReason,
    IReadOnlyList<int> BoundTextureSlots,
    IReadOnlyList<int> ReferencedIniParamSlots,
    bool UsesViewNormalDot,
    int LiftedInstructionCount,
    DxbcPostAlbedoCelSoften? CelSoften = null,
    DxbcPostAlbedoPaintBlend? PaintBlend = null);

/// <summary>
/// Generic SM4/5 DXBC assembly to SM6 Compute HLSL lifter for <see cref="ShaderRegexIntentKind.AlbedoSurfaceBakeInjection"/>.
/// Translates arbitrary DXBC assembly blocks that read high-slot 2D textures + IniParams (t120) and mutate a captured
/// Albedo/Diffuse register into a self-contained samplerless SM6 Compute Shader (<c>Texture2D.Load</c> bilinear wrap)
/// suitable for on-demand DX12 <c>RWTexture2D</c> offscreen baking.
/// Zero character-name, author-name, or fixed slot-number hardcoding.
/// </summary>
internal static partial class DxbcAsmToHlslLifter
{
    public const float BasisNodeGraze = 0.08f;
    public const float BasisNodeMid = 0.68f;
    public const float BasisNodeFace = 1.00f;
    public const float DefaultReferenceNdv = BasisNodeMid;
    // Canonical screen-space UV footprint (~145 screen px per UV tile at normal 3rd-person distance),
    // preventing baked micro-weave high-frequency aliasing/moire when DXBC shaders use deriv_rtx/rty fade.
    public const float DefaultScreenUvStep = 0.0069f;

    private static readonly Regex DclTex2DSlotRegex = new(
        @"dcl_resource_texture2d\s*(?:\([^)]*\))?\s+t(?<slot>\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CapturePlaceholderRegex = new(
        @"^\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)\}$",
        RegexOptions.Compiled);

    private static readonly Regex OperandRegRegex = new(
        @"^(?<neg>-)?(?<abs>\|)?(?<reg>\$\{[A-Za-z_][A-Za-z0-9_]*\}|[rvtso]\d+)(?:\.(?:\$\{(?<capSwz>[A-Za-z_][A-Za-z0-9_]*)\}|(?<swz>[xyzwrgba]{1,4})))?(?<absEnd>\|)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LiteralOperandRegex = new(
        @"^(?<neg>-)?l\((?<args>[^)]*)\)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LdTex1DOrBufRegex = new(
        @"^ld_indexable\((?:texture1d|buffer)\)(?:\([^)]*\))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Sample2DRegex = new(
        @"^sample(?:_[a-z0-9]+)?_indexable\(texture2d\)(?:\([^)]*\))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static DxbcAlbedoLiftResult TryLiftToComputeHlsl(
        MatchedShaderRegexIntent intent,
        float referenceNdv = DefaultReferenceNdv)
    {
        if (intent.Kind != ShaderRegexIntentKind.AlbedoSurfaceBakeInjection
            || string.IsNullOrWhiteSpace(intent.ReplaceText)
            || string.IsNullOrWhiteSpace(intent.AlbedoCaptureName))
        {
            return new DxbcAlbedoLiftResult(false, null, "Intent is not an AlbedoSurfaceBakeInjection with valid ReplaceText.", [], [], false, 0);
        }

        var albedoCap = intent.AlbedoCaptureName!;
        var albedoSwz = string.IsNullOrWhiteSpace(intent.AlbedoWriteSwizzle)
            ? "xyz"
            : intent.AlbedoWriteSwizzle!.ToLowerInvariant();
        if (albedoSwz.Length < 3)
        {
            albedoSwz = "xyz";
        }
        var albedoWrite3 = albedoSwz.Length >= 3 ? albedoSwz[..3] : "xyz";

        var texSlots = new SortedSet<int>();
        if (!string.IsNullOrWhiteSpace(intent.InsertDeclarationsText))
        {
            foreach (Match m in DclTex2DSlotRegex.Matches(intent.InsertDeclarationsText))
            {
                if (int.TryParse(m.Groups["slot"].Value, out var sl) && sl is >= 1 and <= 119)
                {
                    texSlots.Add(sl);
                }
            }
        }
        foreach (var sl in intent.DeclaredHighSrvSlots)
        {
            if (sl is >= 1 and <= 119)
            {
                texSlots.Add(sl);
            }
        }

        var tempVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (intent.TempNames is not null)
        {
            foreach (var t in intent.TempNames)
            {
                tempVars.Add(t);
            }
        }

        var rawLines = intent.ReplaceText!
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n');

        var bodySb = new StringBuilder();
        var indent = 1;
        var ifDepth = 0;
        var instCount = 0;
        var usesViewNormalDot = false;
        var usesCapturedNormal = false;
        var usesCapturedView = false;
        var iniSlots = new SortedSet<int>();
        var usedTexSlots = new SortedSet<int>();
        var discoveredTemps = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var writtenVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var readOnlyDirectionCaps = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var capSwizzleMap = new Dictionary<string, char>(StringComparer.OrdinalIgnoreCase);

        // Analytical UV-gradient scale tracker per register channel (for deriv_rtx*/deriv_rty* on UV-derived regs).
        var uvDerivScale = new Dictionary<string, string?[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["v0"] = ["1.0f", "1.0f", null, null],
            ["v1"] = ["1.0f", "1.0f", null, null]
        };

        // Generic post-albedo patch tracking (detects optional cel-shadow ramp softening and post-gamma paint blend).
        var albedoWritten = false;
        var inPostAlbedoSection = false;
        string? albedoMaskExpr = null;
        string? albedoMaskRegKey = null;
        var scalarAffineNdl = new Dictionary<string, (float BaseVal, float NdlScale)>(StringComparer.OrdinalIgnoreCase);
        var scaledColorAffineNdl = new Dictionary<string, (float BaseVal, float NdlScale)>(StringComparer.OrdinalIgnoreCase);
        var maskScaleFactor = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var pendingSubTarget = new Dictionary<string, (string SrcKey, string TargetCap)>(StringComparer.OrdinalIgnoreCase);
        DxbcPostAlbedoCelSoften? detectedCelSoften = null;
        DxbcPostAlbedoPaintBlend? detectedPaintBlend = null;

        void SetUvScale(string varIdent, string mask, Func<int, string?> valueForSlot)
        {
            if (!uvDerivScale.TryGetValue(varIdent, out var arr))
            {
                arr = new string?[4];
                uvDerivScale[varIdent] = arr;
            }
            foreach (var idx in MaskToSlotIndices(mask))
            {
                arr[idx] = valueForSlot(idx);
            }
        }

        string? LookupUvScale(string rawOperand, int slotIdx)
        {
            var m = OperandRegRegex.Match(rawOperand.Trim());
            if (!m.Success) return null;
            var reg = m.Groups["reg"].Value;
            string key;
            if (reg.StartsWith("${", StringComparison.Ordinal) && reg.EndsWith('}'))
                key = ToRegIdent(reg[2..^1]);
            else if (reg.Equals("v0", StringComparison.OrdinalIgnoreCase))
                key = "v0";
            else if (reg.Equals("v1", StringComparison.OrdinalIgnoreCase))
                key = "v1";
            else if (reg.StartsWith('r') || reg.StartsWith('R'))
                key = ToRegIdent(reg.ToLowerInvariant());
            else
                return null;
            if (!uvDerivScale.TryGetValue(key, out var arr)) return null;
            var swz = ResolveSwizzleFromMatch(m, capSwizzleMap);
            var ch = swz.Length == 1 ? swz[0] : swz[Math.Min(slotIdx, swz.Length - 1)];
            var srcIdx = ch switch { 'x' or 'r' => 0, 'y' or 'g' => 1, 'z' or 'b' => 2, 'w' or 'a' => 3, _ => 0 };
            return arr[srcIdx];
        }

        static string? CombineUvScaleAdd(string? a, string? b)
        {
            if (string.IsNullOrEmpty(a)) return b;
            if (string.IsNullOrEmpty(b)) return a;
            return a.Equals(b, StringComparison.Ordinal) ? a : $"max({a}, {b})";
        }

        static string CombineUvScaleMul(string uvScale, string scalarFactorExpr)
        {
            return uvScale == "1.0f" ? $"abs({scalarFactorExpr})" : $"({uvScale} * abs({scalarFactorExpr}))";
        }

        string? TryCanonicalChannelKey(string rawOperand, int slotIdx = 0)
        {
            var m = OperandRegRegex.Match(rawOperand.Trim());
            if (!m.Success) return null;
            var reg = m.Groups["reg"].Value;
            string baseName;
            if (reg.StartsWith("${", StringComparison.Ordinal) && reg.EndsWith('}'))
                baseName = ToRegIdent(reg[2..^1]);
            else if (reg.StartsWith('r') || reg.StartsWith('R'))
                baseName = ToRegIdent(reg.ToLowerInvariant());
            else
                return null;
            var swz = ResolveSwizzleFromMatch(m, capSwizzleMap);
            var ch = swz.Length == 1 ? swz[0] : swz[Math.Min(slotIdx, swz.Length - 1)];
            return $"{baseName}.{ch}";
        }

        static bool TryParseScalarFloatLiteral(string rawOperand, out float val)
        {
            val = 0f;
            var m = LiteralOperandRegex.Match(rawOperand.Trim());
            if (!m.Success) return false;
            var first = m.Groups["args"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            if (first is null || !float.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out val)) return false;
            if (m.Groups["neg"].Success) val = -val;
            return true;
        }

        void MarkCaptureVectorUsed(bool hitN, bool hitV)
        {
            if (hitN) { usesCapturedNormal = true; usesViewNormalDot = true; }
            if (hitV) { usesCapturedView = true; usesViewNormalDot = true; }
        }

        foreach (var raw in rawLines)
        {
            var line = raw.Trim();
            if (line.EndsWith(@"\n", StringComparison.Ordinal))
            {
                line = line[..^2].Trim();
            }
            if (string.IsNullOrEmpty(line) || line.StartsWith(';'))
            {
                continue;
            }
            // Skip original block anchor placeholders like `${blk}`, `${ramp}`, `${tone}`.
            // Any anchor appearing after the albedo register has been written marks a post-albedo section.
            if (CapturePlaceholderRegex.IsMatch(line))
            {
                if (albedoWritten)
                {
                    inPostAlbedoSection = true;
                }
                continue;
            }

            var spaceIdx = line.IndexOfAny([' ', '\t']);
            var rawOp = spaceIdx >= 0 ? line[..spaceIdx] : line;
            var argPart = spaceIdx >= 0 ? line[(spaceIdx + 1)..].Trim() : string.Empty;
            var opLower = rawOp.ToLowerInvariant();

            if (opLower == "endif")
            {
                if (ifDepth <= 0)
                {
                    return new DxbcAlbedoLiftResult(false, null, "Unbalanced `endif` in DXBC Replace block.", [], [], false, instCount);
                }
                ifDepth--;
                indent--;
                AppendIndented(bodySb, indent, "}");
                continue;
            }
            if (opLower == "else")
            {
                if (ifDepth <= 0)
                {
                    return new DxbcAlbedoLiftResult(false, null, "Unbalanced `else` in DXBC Replace block.", [], [], false, instCount);
                }
                AppendIndented(bodySb, indent - 1, "} else {");
                continue;
            }

            var args = SplitOperands(argPart);
            if (opLower is "if_nz" or "if_z")
            {
                if (args.Count != 1)
                {
                    return new DxbcAlbedoLiftResult(false, null, $"Malformed `{rawOp}` statement: `{line}`", [], [], false, instCount);
                }
                if (!TryFormatScalarExpr(args[0], albedoCap, intent.NormalCaptureName, intent.ViewCaptureName, tempVars, discoveredTemps, capSwizzleMap, out var condExpr, out var hitN, out var hitV, out var err))
                {
                    return new DxbcAlbedoLiftResult(false, null, $"{rawOp}: {err}", [], [], false, instCount);
                }
                MarkCaptureVectorUsed(hitN, hitV);
                var test = opLower == "if_nz" ? $"pb_nz({condExpr})" : $"!pb_nz({condExpr})";
                AppendIndented(bodySb, indent, $"if ({test}) {{");
                ifDepth++;
                indent++;
                instCount++;
                continue;
            }

            // Strip `_sat` modifier.
            var saturate = false;
            var baseOp = opLower;
            if (baseOp.EndsWith("_sat", StringComparison.Ordinal))
            {
                saturate = true;
                baseOp = baseOp[..^4];
            }

            if (LdTex1DOrBufRegex.IsMatch(baseOp))
            {
                // ld_indexable(texture1d)(float,float,float,float) dst.mask, l(idx, 0), t120.swz
                if (args.Count < 3)
                {
                    return new DxbcAlbedoLiftResult(false, null, $"Malformed ld_indexable: `{line}`", [], [], false, instCount);
                }
                if (!TryParseDestOperand(args[0], albedoCap, tempVars, discoveredTemps, writtenVars, capSwizzleMap, out var dstName, out var dstMask, out var dstErr))
                {
                    return new DxbcAlbedoLiftResult(false, null, $"ld_indexable dst: {dstErr}", [], [], false, instCount);
                }
                if (!TryParseFirstIntLiteral(args[1], out var idxSlot))
                {
                    return new DxbcAlbedoLiftResult(false, null, $"ld_indexable non-literal index: `{args[1]}`", [], [], false, instCount);
                }
                if (!TryParseTextureOperand(args[2], out var texSlot, out var texSwz))
                {
                    return new DxbcAlbedoLiftResult(false, null, $"ld_indexable texture operand: `{args[2]}`", [], [], false, instCount);
                }
                if (texSlot != 120)
                {
                    return new DxbcAlbedoLiftResult(false, null, $"Unsupported ld_indexable texture1d/buffer slot t{texSlot} (only t120 IniParams supported).", [], [], false, instCount);
                }
                iniSlots.Add(idxSlot);
                var rhs = ApplySwizzleByMask($"pb_iniparams.Load(int2({idxSlot}, 0))", texSwz, dstMask);
                EmitAssign(bodySb, indent, dstName, dstMask, rhs, saturate);
                SetUvScale(dstName, dstMask, _ => null);
                instCount++;
                continue;
            }

            if (Sample2DRegex.IsMatch(baseOp))
            {
                // sample_l_indexable(texture2d)(...) dst.mask, uv.xyxx, tN.xyzw, s0, l(0.0)
                // sample_d_indexable(texture2d)(...) dst.mask, uv.xyxx, tN.xyzw, s0, ddx, ddy
                // sample_indexable(texture2d)(...)   dst.mask, uv.xyxx, tN.xyzw, s0
                if (args.Count < 4)
                {
                    return new DxbcAlbedoLiftResult(false, null, $"Malformed sample_indexable: `{line}`", [], [], false, instCount);
                }
                if (!TryParseDestOperand(args[0], albedoCap, tempVars, discoveredTemps, writtenVars, capSwizzleMap, out var dstName, out var dstMask, out var dstErr))
                {
                    return new DxbcAlbedoLiftResult(false, null, $"sample dst: {dstErr}", [], [], false, instCount);
                }
                if (!TryFormatVectorExpr(args[1], [0, 1], albedoCap, intent.NormalCaptureName, intent.ViewCaptureName, tempVars, discoveredTemps, capSwizzleMap, out var uvExpr, out var uvHitN, out var uvHitV, out var uvErr))
                {
                    return new DxbcAlbedoLiftResult(false, null, $"sample uv: {uvErr}", [], [], false, instCount);
                }
                MarkCaptureVectorUsed(uvHitN, uvHitV);
                if (!TryParseTextureOperand(args[2], out var texSlot, out var texSwz) || !texSlots.Contains(texSlot))
                {
                    return new DxbcAlbedoLiftResult(false, null, $"sample undeclared texture slot: `{args[2]}`", [], [], false, instCount);
                }
                usedTexSlots.Add(texSlot);
                var sampleCall = $"pb_sample2d_wrap(pb_tex_{texSlot}, {uvExpr})";
                var rhs = ApplySwizzleByMask(sampleCall, texSwz, dstMask);
                EmitAssign(bodySb, indent, dstName, dstMask, rhs, saturate);
                var uvHasGrad = LookupUvScale(args[1], 0) is not null || LookupUvScale(args[1], 1) is not null;
                SetUvScale(dstName, dstMask, _ => uvHasGrad ? "1.0f" : null);
                instCount++;
                continue;
            }

            if (baseOp is "deriv_rtx_coarse" or "deriv_rtx_fine" or "deriv_rtx"
                or "deriv_rty_coarse" or "deriv_rty_fine" or "deriv_rty")
            {
                if (args.Count != 2)
                {
                    return new DxbcAlbedoLiftResult(false, null, $"Malformed deriv op: `{line}`", [], [], false, instCount);
                }
                if (!TryParseDestOperand(args[0], albedoCap, tempVars, discoveredTemps, writtenVars, capSwizzleMap, out var dstName, out var dstMask, out var dstErr))
                {
                    return new DxbcAlbedoLiftResult(false, null, $"deriv dst: {dstErr}", [], [], false, instCount);
                }
                var isX = baseOp.StartsWith("deriv_rtx", StringComparison.Ordinal);
                var srcM = OperandRegRegex.Match(args[1].Trim());
                var dstIndices = MaskToSlotIndices(dstMask);
                string rhs;
                if (srcM.Success)
                {
                    var swz = ResolveSwizzleFromMatch(srcM, capSwizzleMap);
                    var comps = new List<string>(dstIndices.Length);
                    var stepLit = FormatFloatLiteral(DefaultScreenUvStep);
                    foreach (var sIdx in dstIndices)
                    {
                        var ch = swz[Math.Min(sIdx, swz.Length - 1)];
                        var scale = LookupUvScale(args[1], sIdx);
                        var activeAxis = dstIndices.Length == 1
                            || (isX && ch is 'x' or 'r')
                            || (!isX && ch is 'y' or 'g');
                        if (activeAxis && !string.IsNullOrEmpty(scale))
                        {
                            comps.Add(scale == "1.0f" ? stepLit : $"({stepLit} * {scale})");
                        }
                        else
                        {
                            comps.Add("0.0f");
                        }
                    }
                    rhs = WrapFloatVec(comps);
                }
                else
                {
                    rhs = ZeroFloatVec(dstMask.Length);
                }
                EmitAssign(bodySb, indent, dstName, dstMask, rhs, saturate);
                SetUvScale(dstName, dstMask, _ => null);
                instCount++;
                continue;
            }

            if (baseOp is "dp2" or "dp3" or "dp4")
            {
                int[] dotIndices = baseOp == "dp2" ? [0, 1] : (baseOp == "dp3" ? [0, 1, 2] : [0, 1, 2, 3]);
                if (args.Count != 3)
                {
                    return new DxbcAlbedoLiftResult(false, null, $"Malformed {baseOp}: `{line}`", [], [], false, instCount);
                }
                if (!TryParseDestOperand(args[0], albedoCap, tempVars, discoveredTemps, writtenVars, capSwizzleMap, out var dstName, out var dstMask, out var dstErr))
                {
                    return new DxbcAlbedoLiftResult(false, null, $"{baseOp} dst: {dstErr}", [], [], false, instCount);
                }

                // Detect `dp3 dst, ${nreg}.*, ${vreg}.*` (view-normal dot product).
                if (baseOp == "dp3"
                    && !string.IsNullOrEmpty(intent.NormalCaptureName)
                    && !string.IsNullOrEmpty(intent.ViewCaptureName)
                    && IsCapturePair(args[1], args[2], intent.NormalCaptureName!, intent.ViewCaptureName!))
                {
                    usesViewNormalDot = true;
                    const string ndvExpr = "pb_ndv";
                    var rhs = dstMask.Length == 1 ? ndvExpr : $"float{dstMask.Length}({string.Join(", ", Enumerable.Repeat(ndvExpr, dstMask.Length))})";
                    EmitAssign(bodySb, indent, dstName, dstMask, rhs, saturate);
                    instCount++;
                    continue;
                }

                // Structurally detect read-before-write 3D direction captures normalized via `dp3 dst, ${cap}, ${cap}` (e.g. caller light vector).
                if (baseOp == "dp3"
                    && TryExtractCapturedRegName(args[1], out var capA)
                    && TryExtractCapturedRegName(args[2], out var capB)
                    && capA.Equals(capB, StringComparison.OrdinalIgnoreCase)
                    && !capA.Equals(albedoCap, StringComparison.OrdinalIgnoreCase)
                    && !tempVars.Contains(capA)
                    && !writtenVars.Contains(capA)
                    && !(intent.NormalCaptureName is not null && capA.Equals(intent.NormalCaptureName, StringComparison.OrdinalIgnoreCase))
                    && !(intent.ViewCaptureName is not null && capA.Equals(intent.ViewCaptureName, StringComparison.OrdinalIgnoreCase)))
                {
                    readOnlyDirectionCaps.Add(capA);
                }

                string? bErr = null;
                bool hitNa = false, hitVa = false, hitNb = false, hitVb = false;
                if (!TryFormatVectorExpr(args[1], dotIndices, albedoCap, intent.NormalCaptureName, intent.ViewCaptureName, tempVars, discoveredTemps, capSwizzleMap, out var aExpr, out hitNa, out hitVa, out var aErr)
                    || !TryFormatVectorExpr(args[2], dotIndices, albedoCap, intent.NormalCaptureName, intent.ViewCaptureName, tempVars, discoveredTemps, capSwizzleMap, out var bExpr, out hitNb, out hitVb, out bErr))
                {
                    return new DxbcAlbedoLiftResult(false, null, $"{baseOp} src: {aErr ?? bErr}", [], [], false, instCount);
                }
                MarkCaptureVectorUsed(hitNa || hitNb, hitVa || hitVb);
                var dotExpr = $"dot({aExpr}, {bExpr})";
                var finalRhs = dstMask.Length == 1 ? dotExpr : $"(float{dstMask.Length})({dotExpr})";
                EmitAssign(bodySb, indent, dstName, dstMask, finalRhs, saturate);
                instCount++;
                continue;
            }

            // Standard component-wise unary / binary / ternary ops.
            if (!TryLiftComponentWiseOp(
                    baseOp,
                    args,
                    albedoCap,
                    intent.NormalCaptureName,
                    intent.ViewCaptureName,
                    tempVars,
                    discoveredTemps,
                    writtenVars,
                    capSwizzleMap,
                    out var cDstName,
                    out var cDstMask,
                    out var cRhs,
                    out var cHitN,
                    out var cHitV,
                    out var cErr))
            {
                return new DxbcAlbedoLiftResult(false, null, $"Unsupported/invalid DXBC instruction `{rawOp}` at `{line}`: {cErr}", [], [], false, instCount);
            }
            MarkCaptureVectorUsed(cHitN, cHitV);

            EmitAssign(bodySb, indent, cDstName, cDstMask, cRhs, saturate);

            // Propagate analytical UV-gradient scale through component-wise ops.
            switch (baseOp)
            {
                case "mov":
                    SetUvScale(cDstName, cDstMask, idx => LookupUvScale(args[1], idx));
                    break;
                case "add" or "min" or "max":
                    SetUvScale(cDstName, cDstMask, idx => CombineUvScaleAdd(LookupUvScale(args[1], idx), LookupUvScale(args[2], idx)));
                    break;
                case "movc":
                    SetUvScale(cDstName, cDstMask, idx => CombineUvScaleAdd(LookupUvScale(args[2], idx), LookupUvScale(args[3], idx)));
                    break;
                case "mul":
                    SetUvScale(cDstName, cDstMask, idx =>
                    {
                        var sa = LookupUvScale(args[1], idx);
                        var sb = LookupUvScale(args[2], idx);
                        if (!string.IsNullOrEmpty(sa) && string.IsNullOrEmpty(sb)
                            && TryFormatVectorExpr(args[2], [idx], albedoCap, intent.NormalCaptureName, intent.ViewCaptureName, tempVars, discoveredTemps, capSwizzleMap, out var bScalar, out _, out _, out _))
                            return CombineUvScaleMul(sa, bScalar);
                        if (!string.IsNullOrEmpty(sb) && string.IsNullOrEmpty(sa)
                            && TryFormatVectorExpr(args[1], [idx], albedoCap, intent.NormalCaptureName, intent.ViewCaptureName, tempVars, discoveredTemps, capSwizzleMap, out var aScalar, out _, out _, out _))
                            return CombineUvScaleMul(sb, aScalar);
                        return CombineUvScaleAdd(sa, sb);
                    });
                    break;
                case "mad":
                    SetUvScale(cDstName, cDstMask, idx =>
                    {
                        var sa = LookupUvScale(args[1], idx);
                        var sb = LookupUvScale(args[2], idx);
                        var sc = LookupUvScale(args[3], idx);
                        string? prod = null;
                        if (!string.IsNullOrEmpty(sa) && string.IsNullOrEmpty(sb)
                            && TryFormatVectorExpr(args[2], [idx], albedoCap, intent.NormalCaptureName, intent.ViewCaptureName, tempVars, discoveredTemps, capSwizzleMap, out var bScalar, out _, out _, out _))
                            prod = CombineUvScaleMul(sa, bScalar);
                        else if (!string.IsNullOrEmpty(sb) && string.IsNullOrEmpty(sa)
                            && TryFormatVectorExpr(args[1], [idx], albedoCap, intent.NormalCaptureName, intent.ViewCaptureName, tempVars, discoveredTemps, capSwizzleMap, out var aScalar, out _, out _, out _))
                            prod = CombineUvScaleMul(sb, aScalar);
                        else
                            prod = CombineUvScaleAdd(sa, sb);
                        return CombineUvScaleAdd(prod, sc);
                    });
                    break;
                default:
                    SetUvScale(cDstName, cDstMask, _ => null);
                    break;
            }

            // Track generic albedo coverage mask and post-albedo cel-shadow / paint blend patches.
            var dstIsAlbedoCap = TryExtractCapturedRegName(args[0], out var dstCapName)
                && dstCapName.Equals(albedoCap, StringComparison.OrdinalIgnoreCase);
            if (dstIsAlbedoCap)
            {
                albedoWritten = true;
                // Pattern: `mad ${dreg}.xyz, delta, ${mask}.xxxx, ${dreg}.xyz`
                if (baseOp == "mad" && args.Count == 4
                    && TryCanonicalChannelKey(args[2], 0) is string mKey
                    && TryFormatScalarExpr(args[2], albedoCap, intent.NormalCaptureName, intent.ViewCaptureName, tempVars, discoveredTemps, capSwizzleMap, out var mExpr, out _, out _, out _))
                {
                    albedoMaskRegKey = mKey;
                    albedoMaskExpr = mExpr;
                }
            }
            else if (baseOp == "mad" && args.Count == 4 && cDstMask.Length == 1
                && TryParseScalarFloatLiteral(args[2], out var affNdl)
                && TryParseScalarFloatLiteral(args[3], out var affBase)
                && TryCanonicalChannelKey(args[0], 0) is string affDstKey)
            {
                scalarAffineNdl[affDstKey] = (affBase, affNdl);
            }
            else if (baseOp == "mul" && args.Count == 3)
            {
                if (cDstMask.Length >= 3
                    && TryCanonicalChannelKey(args[2], 0) is string scKey
                    && scalarAffineNdl.TryGetValue(scKey, out var scAff)
                    && TryExtractCapturedRegName(args[0], out var scDstCap))
                {
                    scaledColorAffineNdl[ToRegIdent(scDstCap)] = scAff;
                }
                else if (inPostAlbedoSection && cDstMask.Length == 1
                    && albedoMaskRegKey is not null
                    && TryCanonicalChannelKey(args[1], 0) is string mulMaskKey
                    && mulMaskKey.Equals(albedoMaskRegKey, StringComparison.OrdinalIgnoreCase)
                    && TryParseScalarFloatLiteral(args[2], out var blendK)
                    && blendK is > 0f and <= 1.0f
                    && TryCanonicalChannelKey(args[0], 0) is string scaledMaskDstKey)
                {
                    maskScaleFactor[scaledMaskDstKey] = blendK;
                }
            }
            else if (inPostAlbedoSection && baseOp == "add" && args.Count == 3
                && args[2].TrimStart().StartsWith('-')
                && TryExtractCapturedRegName(args[2], out var subTargetCap)
                && !subTargetCap.Equals(albedoCap, StringComparison.OrdinalIgnoreCase)
                && !tempVars.Contains(subTargetCap)
                && TryCanonicalChannelKey(args[0], 0) is string subDstKey
                && TryCanonicalChannelKey(args[1], 0) is string subSrcKey)
            {
                pendingSubTarget[subDstKey] = (subSrcKey, subTargetCap);
            }

            if (inPostAlbedoSection && baseOp == "mad" && args.Count == 4
                && TryExtractCapturedRegName(args[0], out var postCap)
                && !postCap.Equals(albedoCap, StringComparison.OrdinalIgnoreCase)
                && !tempVars.Contains(postCap)
                && TryCanonicalChannelKey(args[1], 0) is string madDeltaKey
                && pendingSubTarget.TryGetValue(madDeltaKey, out var subInfo)
                && subInfo.TargetCap.Equals(postCap, StringComparison.OrdinalIgnoreCase)
                && TryCanonicalChannelKey(args[2], 0) is string weightKey)
            {
                // Case A: Single-channel post-ramp cel-shadow softening `mad ${shade}.z, (aff - ${shade}.z), ${mask}, ${shade}.z`
                if (detectedCelSoften is null
                    && cDstMask.Length == 1
                    && albedoMaskRegKey is not null
                    && weightKey.Equals(albedoMaskRegKey, StringComparison.OrdinalIgnoreCase)
                    && scalarAffineNdl.TryGetValue(subInfo.SrcKey, out var celAff)
                    && celAff.BaseVal is >= 0.4f and <= 1.0f
                    && celAff.NdlScale is >= 0.0f and <= 0.6f)
                {
                    detectedCelSoften = new DxbcPostAlbedoCelSoften(celAff.BaseVal, celAff.NdlScale);
                }
                // Case B: Post-tone RGB paint override `mad ${paint}.${r/g/b}, (${scaledColor} - ${paint}), (k * ${mask}), ${paint}`
                else if (detectedPaintBlend is null)
                {
                    var blendW = 0f;
                    if (maskScaleFactor.TryGetValue(weightKey, out var scaledW))
                        blendW = scaledW;
                    else if (albedoMaskRegKey is not null && weightKey.Equals(albedoMaskRegKey, StringComparison.OrdinalIgnoreCase))
                        blendW = 1.0f;

                    var srcRegBase = subInfo.SrcKey.Split('.')[0];
                    if (blendW > 0f && scaledColorAffineNdl.TryGetValue(srcRegBase, out var ptAff)
                        && ptAff.BaseVal is >= 0.2f and <= 1.5f
                        && ptAff.NdlScale is >= 0.0f and <= 0.6f)
                    {
                        detectedPaintBlend = new DxbcPostAlbedoPaintBlend(blendW, ptAff.BaseVal, ptAff.NdlScale);
                    }
                }
            }

            instCount++;
        }

        if (ifDepth != 0)
        {
            return new DxbcAlbedoLiftResult(false, null, $"Unclosed `if` block(s) in DXBC Replace body (remaining depth={ifDepth}).", [], [], false, instCount);
        }

        if (instCount == 0)
        {
            return new DxbcAlbedoLiftResult(false, null, "No liftable DXBC instructions found.", [], [], false, 0);
        }

        var emitGrazeMaskAlpha = usesViewNormalDot
            && !string.IsNullOrEmpty(albedoMaskExpr)
            && (detectedCelSoften is not null || detectedPaintBlend is not null);
        var finalSlots = usedTexSlots.Count > 0 ? usedTexSlots : texSlots;
        var hlsl = BuildFinalComputeHlsl(
            finalSlots,
            tempVars.Union(discoveredTemps, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            albedoCap,
            albedoWrite3,
            usesCapturedNormal ? intent.NormalCaptureName : null,
            usesCapturedView ? intent.ViewCaptureName : null,
            readOnlyDirectionCaps,
            bodySb.ToString(),
            usesViewNormalDot,
            emitGrazeMaskAlpha ? albedoMaskExpr : null,
            referenceNdv);

        return new DxbcAlbedoLiftResult(
            Succeeded: true,
            ComputeHlslSource: hlsl,
            FailureReason: null,
            BoundTextureSlots: finalSlots.ToList(),
            ReferencedIniParamSlots: iniSlots.ToList(),
            UsesViewNormalDot: usesViewNormalDot,
            LiftedInstructionCount: instCount,
            CelSoften: emitGrazeMaskAlpha ? detectedCelSoften : null,
            PaintBlend: emitGrazeMaskAlpha ? detectedPaintBlend : null);
    }

    private static string BuildFinalComputeHlsl(
        SortedSet<int> texSlots,
        List<string> allTempNames,
        string albedoCap,
        string albedoWrite3,
        string? synthesizedNormalCap,
        string? synthesizedViewCap,
        SortedSet<string> readOnlyDirectionCaps,
        string bodyCode,
        bool usesViewNormalDot,
        string? grazeMaskAlphaExpr,
        float referenceNdv)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// Auto-lifted by Project Bunny Converter V4 (DxbcAsmToHlslLifter)");
        sb.AppendLine("// Samplerless bilinear Texture2D.Load SM6 Compute Shader for offscreen Albedo baking.");
        sb.AppendLine();
        sb.AppendLine("Texture2D<float4> pb_src_diffuse : register(t0);");
        sb.AppendLine("Texture1D<float4> pb_iniparams : register(t120);");
        foreach (var sl in texSlots)
        {
            sb.AppendLine($"Texture2D<float4> pb_tex_{sl} : register(t{sl});");
        }
        sb.AppendLine("RWTexture2D<float4> pb_dst_diffuse : register(u0);");
        var hasMaskAlpha = usesViewNormalDot && !string.IsNullOrEmpty(grazeMaskAlphaExpr);
        if (usesViewNormalDot)
        {
            sb.AppendLine(hasMaskAlpha
                ? "RWTexture2D<float4> pb_dst_graze : register(u1);"
                : "RWTexture2D<float3> pb_dst_graze : register(u1);");
            sb.AppendLine("RWTexture2D<float3> pb_dst_face : register(u2);");
        }
        sb.AppendLine();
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
        sb.AppendLine();
        sb.AppendLine("float4 pb_sample2d_wrap(Texture2D<float4> tex, float2 uv)");
        sb.AppendLine("{");
        sb.AppendLine("    uint tw = 0, th = 0;");
        sb.AppendLine("    tex.GetDimensions(tw, th);");
        sb.AppendLine("    if (tw == 0 || th == 0) return float4(0.0f, 0.0f, 0.0f, 0.0f);");
        sb.AppendLine("    float2 wuv = frac(uv);");
        sb.AppendLine("    float2 fc = wuv * float2((float)tw, (float)th) - 0.5f;");
        sb.AppendLine("    int2 i0 = (int2)floor(fc);");
        sb.AppendLine("    float2 f = fc - (float2)i0;");
        sb.AppendLine("    int iw = (int)tw;");
        sb.AppendLine("    int ih = (int)th;");
        sb.AppendLine("    int x0 = ((i0.x % iw) + iw) % iw;");
        sb.AppendLine("    int y0 = ((i0.y % ih) + ih) % ih;");
        sb.AppendLine("    int x1 = (x0 + 1) % iw;");
        sb.AppendLine("    int y1 = (y0 + 1) % ih;");
        sb.AppendLine("    float4 c00 = tex.Load(int3(x0, y0, 0));");
        sb.AppendLine("    float4 c10 = tex.Load(int3(x1, y0, 0));");
        sb.AppendLine("    float4 c01 = tex.Load(int3(x0, y1, 0));");
        sb.AppendLine("    float4 c11 = tex.Load(int3(x1, y1, 0));");
        sb.AppendLine("    return lerp(lerp(c00, c10, f.x), lerp(c01, c11, f.x), f.y);");
        sb.AppendLine("}");
        sb.AppendLine();
        var albedoVar = ToRegIdent(albedoCap);
        if (usesViewNormalDot)
        {
            sb.AppendLine(hasMaskAlpha
                ? "float4 pb_eval_albedo(float2 pb_uv, float2 pb_inv_size, float4 pb_base, float pb_ndv)"
                : "float3 pb_eval_albedo(float2 pb_uv, float2 pb_inv_size, float4 pb_base, float pb_ndv)");
            sb.AppendLine("{");
            sb.AppendLine("    float4 v0 = float4(pb_uv, 0.0f, 0.0f);");
            sb.AppendLine("    float4 v1 = float4(pb_uv, 0.0f, 0.0f);");
            sb.AppendLine($"    float4 {albedoVar} = float4(0.0f, 0.0f, 0.0f, 1.0f);");
            sb.AppendLine($"    {albedoVar}.{albedoWrite3} = pb_base.xyz;");

            var normalVar = !string.IsNullOrEmpty(synthesizedNormalCap) ? ToRegIdent(synthesizedNormalCap!) : null;
            var viewVar = !string.IsNullOrEmpty(synthesizedViewCap) ? ToRegIdent(synthesizedViewCap!) : null;
            if (normalVar is not null)
            {
                // Unit normal (0, 0, 1) across both .xyz and .xyw layouts.
                sb.AppendLine($"    float4 {normalVar} = float4(0.0f, 0.0f, 1.0f, 1.0f);");
            }
            if (viewVar is not null)
            {
                // Unit view vector satisfying dot(N, V) == pb_ndv across both .xyz and .xyw layouts.
                sb.AppendLine("    float pb_sin_ndv = sqrt(saturate(1.0f - pb_ndv * pb_ndv));");
                sb.AppendLine($"    float4 {viewVar} = float4(pb_sin_ndv, 0.0f, pb_ndv, pb_ndv);");
            }

            foreach (var t in allTempNames)
            {
                var tVar = ToRegIdent(t);
                if (tVar.Equals(albedoVar, StringComparison.Ordinal)
                    || (normalVar is not null && tVar.Equals(normalVar, StringComparison.Ordinal))
                    || (viewVar is not null && tVar.Equals(viewVar, StringComparison.Ordinal)))
                {
                    continue;
                }
                if (readOnlyDirectionCaps.Contains(t))
                {
                    // Camera-aligned canonical unit key light so anisotropic/oil specular lobes peak cleanly
                    // at ndv = 1.0 (BasisNodeFace) instead of smearing sheen across grazing/mid cylinder flanks.
                    sb.AppendLine($"    float4 {tVar} = float4(0.0f, 0.12f, 0.9928f, 0.9928f);");
                }
                else
                {
                    sb.AppendLine($"    float4 {tVar} = float4(0.0f, 0.0f, 0.0f, 0.0f);");
                }
            }

            sb.Append(bodyCode);
            if (hasMaskAlpha)
            {
                sb.AppendLine($"    return float4(max({albedoVar}.{albedoWrite3}, 0.0f), saturate({grazeMaskAlphaExpr}));");
            }
            else
            {
                sb.AppendLine($"    return max({albedoVar}.{albedoWrite3}, 0.0f);");
            }
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("[numthreads(8, 8, 1)]");
            sb.AppendLine("void main(uint3 tid : SV_DispatchThreadID)");
            sb.AppendLine("{");
            sb.AppendLine("    uint outW = 0, outH = 0;");
            sb.AppendLine("    pb_dst_diffuse.GetDimensions(outW, outH);");
            sb.AppendLine("    if (tid.x >= outW || tid.y >= outH) return;");
            sb.AppendLine("    float2 pb_inv_size = float2(1.0f / (float)outW, 1.0f / (float)outH);");
            sb.AppendLine("    float2 pb_uv = (float2(tid.xy) + 0.5f) * pb_inv_size;");
            sb.AppendLine("    float4 pb_base = pb_sample2d_wrap(pb_src_diffuse, pb_uv);");
            var midExpr = hasMaskAlpha
                ? $"pb_eval_albedo(pb_uv, pb_inv_size, pb_base, {FormatFloatLiteral(referenceNdv)}).xyz"
                : $"pb_eval_albedo(pb_uv, pb_inv_size, pb_base, {FormatFloatLiteral(referenceNdv)})";
            var faceSuffix = hasMaskAlpha ? ".xyz" : "";
            sb.AppendLine($"    pb_dst_diffuse[tid.xy] = float4({midExpr}, pb_base.a);");
            sb.AppendLine("    uint auxW = 0, auxH = 0;");
            sb.AppendLine("    pb_dst_graze.GetDimensions(auxW, auxH);");
            sb.AppendLine("    if (auxW == outW && auxH == outH)");
            sb.AppendLine("    {");
            sb.AppendLine($"        pb_dst_graze[tid.xy] = pb_eval_albedo(pb_uv, pb_inv_size, pb_base, {FormatFloatLiteral(BasisNodeGraze)});");
            sb.AppendLine($"        pb_dst_face[tid.xy] = pb_eval_albedo(pb_uv, pb_inv_size, pb_base, {FormatFloatLiteral(BasisNodeFace)}){faceSuffix};");
            sb.AppendLine("    }");
            sb.AppendLine("    else if (((tid.x & 1u) == 0u) && ((tid.y & 1u) == 0u))");
            sb.AppendLine("    {");
            sb.AppendLine("        uint2 auxCoord = tid.xy >> 1u;");
            sb.AppendLine("        if (auxCoord.x < auxW && auxCoord.y < auxH)");
            sb.AppendLine("        {");
            sb.AppendLine("            float2 auxInv = float2(1.0f / (float)auxW, 1.0f / (float)auxH);");
            sb.AppendLine("            float2 auxUv = (float2(auxCoord) + 0.5f) * auxInv;");
            sb.AppendLine("            float4 auxBase = pb_sample2d_wrap(pb_src_diffuse, auxUv);");
            sb.AppendLine($"            pb_dst_graze[auxCoord] = pb_eval_albedo(auxUv, pb_inv_size, auxBase, {FormatFloatLiteral(BasisNodeGraze)});");
            sb.AppendLine($"            pb_dst_face[auxCoord] = pb_eval_albedo(auxUv, pb_inv_size, auxBase, {FormatFloatLiteral(BasisNodeFace)}){faceSuffix};");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine("}");
        }
        else
        {
            sb.AppendLine("[numthreads(8, 8, 1)]");
            sb.AppendLine("void main(uint3 tid : SV_DispatchThreadID)");
            sb.AppendLine("{");
            sb.AppendLine("    uint outW = 0, outH = 0;");
            sb.AppendLine("    pb_dst_diffuse.GetDimensions(outW, outH);");
            sb.AppendLine("    if (tid.x >= outW || tid.y >= outH) return;");
            sb.AppendLine("    float2 pb_inv_size = float2(1.0f / (float)outW, 1.0f / (float)outH);");
            sb.AppendLine("    float2 pb_uv = (float2(tid.xy) + 0.5f) * pb_inv_size;");
            sb.AppendLine("    float4 v0 = float4(pb_uv, 0.0f, 0.0f);");
            sb.AppendLine("    float4 v1 = float4(pb_uv, 0.0f, 0.0f);");
            sb.AppendLine("    float4 pb_base = pb_sample2d_wrap(pb_src_diffuse, pb_uv);");
            sb.AppendLine($"    float4 {albedoVar} = float4(0.0f, 0.0f, 0.0f, 1.0f);");
            sb.AppendLine($"    {albedoVar}.{albedoWrite3} = pb_base.xyz;");

            foreach (var t in allTempNames)
            {
                var tVar = ToRegIdent(t);
                if (!tVar.Equals(albedoVar, StringComparison.Ordinal))
                {
                    if (readOnlyDirectionCaps.Contains(t))
                    {
                        sb.AppendLine($"    float4 {tVar} = float4(0.0f, 0.12f, 0.9928f, 0.9928f);");
                    }
                    else
                    {
                        sb.AppendLine($"    float4 {tVar} = float4(0.0f, 0.0f, 0.0f, 0.0f);");
                    }
                }
            }

            sb.Append(bodyCode);
            sb.AppendLine($"    pb_dst_diffuse[tid.xy] = float4(max({albedoVar}.{albedoWrite3}, 0.0f), pb_base.a);");
            sb.AppendLine("}");
        }
        return sb.ToString();
    }

    private static bool TryLiftComponentWiseOp(
        string baseOp,
        List<string> args,
        string albedoCap,
        string? normalCap,
        string? viewCap,
        HashSet<string> tempVars,
        SortedSet<string> discoveredTemps,
        HashSet<string> writtenVars,
        Dictionary<string, char> capSwizzleMap,
        out string dstName,
        out string dstMask,
        out string rhs,
        out bool hitNormalCap,
        out bool hitViewCap,
        out string? error)
    {
        dstName = string.Empty;
        dstMask = string.Empty;
        rhs = string.Empty;
        hitNormalCap = false;
        hitViewCap = false;
        error = null;

        if (args.Count < 2)
        {
            error = "Too few operands";
            return false;
        }

        if (!TryParseDestOperand(args[0], albedoCap, tempVars, discoveredTemps, writtenVars, capSwizzleMap, out dstName, out dstMask, out error))
        {
            return false;
        }

        var slotIndices = MaskToSlotIndices(dstMask);
        var anyN = false;
        var anyV = false;
        string S(int idx)
        {
            if (!TryFormatVectorExpr(args[idx], slotIndices, albedoCap, normalCap, viewCap, tempVars, discoveredTemps, capSwizzleMap, out var expr, out var hn, out var hv, out var sErr))
            {
                throw new FormatException(sErr ?? $"Invalid operand `{args[idx]}`");
            }
            anyN |= hn;
            anyV |= hv;
            return expr;
        }

        try
        {
            switch (baseOp)
            {
                case "mov":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = S(1);
                    return true;
                case "exp":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = $"exp2({S(1)})";
                    return true;
                case "log":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = $"log2({S(1)})";
                    return true;
                case "sqrt":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = $"sqrt({S(1)})";
                    return true;
                case "rsq":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = $"rsqrt({S(1)})";
                    return true;
                case "rcp":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = $"rcp({S(1)})";
                    return true;
                case "frc":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = $"frac({S(1)})";
                    return true;
                case "round_ne":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = $"round({S(1)})";
                    return true;
                case "round_ni":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = $"floor({S(1)})";
                    return true;
                case "round_pi":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = $"ceil({S(1)})";
                    return true;
                case "round_z":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = $"trunc({S(1)})";
                    return true;
                case "ftoi":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = slotIndices.Length == 1
                        ? $"asfloat((int)({S(1)}))"
                        : $"asfloat((int{slotIndices.Length})({S(1)}))";
                    return true;
                case "ftou":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = slotIndices.Length == 1
                        ? $"asfloat((uint)({S(1)}))"
                        : $"asfloat((uint{slotIndices.Length})({S(1)}))";
                    return true;
                case "itof":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = slotIndices.Length == 1
                        ? $"(float)asint({S(1)})"
                        : $"(float{slotIndices.Length})asint({S(1)})";
                    return true;
                case "utof":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = slotIndices.Length == 1
                        ? $"(float)asuint({S(1)})"
                        : $"(float{slotIndices.Length})asuint({S(1)})";
                    return true;
                case "not":
                    if (args.Count != 2) { error = "Expected 2 args"; return false; }
                    rhs = $"pb_not({S(1)})";
                    return true;
                case "add":
                    if (args.Count != 3) { error = "Expected 3 args"; return false; }
                    rhs = $"({S(1)} + {S(2)})";
                    return true;
                case "mul":
                    if (args.Count != 3) { error = "Expected 3 args"; return false; }
                    rhs = $"({S(1)} * {S(2)})";
                    return true;
                case "div":
                    if (args.Count != 3) { error = "Expected 3 args"; return false; }
                    rhs = $"({S(1)} / {S(2)})";
                    return true;
                case "min":
                    if (args.Count != 3) { error = "Expected 3 args"; return false; }
                    rhs = $"min({S(1)}, {S(2)})";
                    return true;
                case "max":
                    if (args.Count != 3) { error = "Expected 3 args"; return false; }
                    rhs = $"max({S(1)}, {S(2)})";
                    return true;
                case "lt":
                    if (args.Count != 3) { error = "Expected 3 args"; return false; }
                    rhs = $"pb_cmp_lt({S(1)}, {S(2)})";
                    return true;
                case "le":
                    if (args.Count != 3) { error = "Expected 3 args"; return false; }
                    rhs = $"pb_cmp_le({S(1)}, {S(2)})";
                    return true;
                case "ge":
                    if (args.Count != 3) { error = "Expected 3 args"; return false; }
                    rhs = $"pb_cmp_ge({S(1)}, {S(2)})";
                    return true;
                case "gt":
                    if (args.Count != 3) { error = "Expected 3 args"; return false; }
                    rhs = $"pb_cmp_gt({S(1)}, {S(2)})";
                    return true;
                case "eq":
                    if (args.Count != 3) { error = "Expected 3 args"; return false; }
                    rhs = $"pb_cmp_eq({S(1)}, {S(2)})";
                    return true;
                case "ne":
                    if (args.Count != 3) { error = "Expected 3 args"; return false; }
                    rhs = $"pb_cmp_ne({S(1)}, {S(2)})";
                    return true;
                case "and":
                    if (args.Count != 3) { error = "Expected 3 args"; return false; }
                    rhs = $"pb_and({S(1)}, {S(2)})";
                    return true;
                case "or":
                    if (args.Count != 3) { error = "Expected 3 args"; return false; }
                    rhs = $"pb_or({S(1)}, {S(2)})";
                    return true;
                case "xor":
                    if (args.Count != 3) { error = "Expected 3 args"; return false; }
                    rhs = $"pb_xor({S(1)}, {S(2)})";
                    return true;
                case "mad":
                    if (args.Count != 4) { error = "Expected 4 args"; return false; }
                    rhs = $"mad({S(1)}, {S(2)}, {S(3)})";
                    return true;
                case "movc":
                    if (args.Count != 4) { error = "Expected 4 args"; return false; }
                    rhs = $"pb_movc({S(1)}, {S(2)}, {S(3)})";
                    return true;
                default:
                    error = $"Unsupported opcode `{baseOp}`";
                    return false;
            }
        }
        catch (FormatException ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            hitNormalCap = anyN;
            hitViewCap = anyV;
        }
    }

    private static string ResolveSwizzleFromMatch(Match m, Dictionary<string, char> capSwizzleMap)
    {
        if (m.Groups["capSwz"].Success)
        {
            var capName = m.Groups["capSwz"].Value;
            if (!capSwizzleMap.TryGetValue(capName, out var ch))
            {
                const string order = "xyzw";
                ch = order[capSwizzleMap.Count % 4];
                capSwizzleMap[capName] = ch;
            }
            return ch.ToString();
        }
        return m.Groups["swz"].Success ? NormalizeSwizzle(m.Groups["swz"].Value) : "xyzw";
    }

    private static bool TryExtractCapturedRegName(string raw, out string captureName)
    {
        captureName = string.Empty;
        var m = OperandRegRegex.Match(raw.Trim());
        if (!m.Success) return false;
        var reg = m.Groups["reg"].Value;
        if (reg.StartsWith("${", StringComparison.Ordinal) && reg.EndsWith('}'))
        {
            captureName = reg[2..^1];
            return true;
        }
        return false;
    }

    private static bool TryParseDestOperand(
        string raw,
        string albedoCap,
        HashSet<string> tempVars,
        SortedSet<string> discoveredTemps,
        HashSet<string> writtenVars,
        Dictionary<string, char> capSwizzleMap,
        out string varName,
        out string mask,
        out string? error)
    {
        varName = string.Empty;
        mask = "xyzw";
        error = null;

        var m = OperandRegRegex.Match(raw.Trim());
        if (!m.Success || m.Groups["neg"].Success || m.Groups["abs"].Success)
        {
            error = $"Invalid destination operand `{raw}`";
            return false;
        }

        var reg = m.Groups["reg"].Value;
        var swz = ResolveSwizzleFromMatch(m, capSwizzleMap);
        if (reg.StartsWith("${", StringComparison.Ordinal) && reg.EndsWith('}'))
        {
            var inner = reg[2..^1];
            writtenVars.Add(inner);
            if (!inner.Equals(albedoCap, StringComparison.OrdinalIgnoreCase) && !tempVars.Contains(inner))
            {
                discoveredTemps.Add(inner);
            }
            varName = ToRegIdent(inner);
            mask = swz;
            return true;
        }
        if (reg.StartsWith('r') || reg.StartsWith('R'))
        {
            var rLower = reg.ToLowerInvariant();
            writtenVars.Add(rLower);
            discoveredTemps.Add(rLower);
            varName = ToRegIdent(rLower);
            mask = swz;
            return true;
        }

        error = $"Unsupported destination register `{reg}`";
        return false;
    }

    private static bool TryFormatScalarExpr(
        string raw,
        string albedoCap,
        string? normalCap,
        string? viewCap,
        HashSet<string> tempVars,
        SortedSet<string> discoveredTemps,
        Dictionary<string, char> capSwizzleMap,
        out string expr,
        out bool hitNormalCap,
        out bool hitViewCap,
        out string? error) =>
        TryFormatVectorExpr(raw, [0], albedoCap, normalCap, viewCap, tempVars, discoveredTemps, capSwizzleMap, out expr, out hitNormalCap, out hitViewCap, out error);

    private static bool TryFormatVectorExpr(
        string raw,
        int[] slotIndices,
        string albedoCap,
        string? normalCap,
        string? viewCap,
        HashSet<string> tempVars,
        SortedSet<string> discoveredTemps,
        Dictionary<string, char> capSwizzleMap,
        out string expr,
        out bool hitNormalCap,
        out bool hitViewCap,
        out string? error)
    {
        expr = string.Empty;
        hitNormalCap = false;
        hitViewCap = false;
        error = null;
        var trimmed = raw.Trim();
        var width = slotIndices.Length;

        var litM = LiteralOperandRegex.Match(trimmed);
        if (litM.Success)
        {
            var neg = litM.Groups["neg"].Success;
            var parts = litM.Groups["args"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .ToList();
            if (parts.Count == 0)
            {
                error = $"Empty literal `{trimmed}`";
                return false;
            }
            var comps = new List<string>(width);
            foreach (var sIdx in slotIndices)
            {
                var p = parts.Count == 1 ? parts[0] : parts[Math.Min(sIdx, parts.Count - 1)];
                comps.Add(FormatDxbcScalarLiteral(p, neg));
            }
            expr = WrapFloatVec(comps);
            return true;
        }

        var regM = OperandRegRegex.Match(trimmed);
        if (!regM.Success)
        {
            error = $"Unrecognized operand `{trimmed}`";
            return false;
        }

        var reg = regM.Groups["reg"].Value;
        var negPrefix = regM.Groups["neg"].Success;
        var absWrap = regM.Groups["abs"].Success;
        var rawSwz = ResolveSwizzleFromMatch(regM, capSwizzleMap);

        string baseIdent;
        if (reg.StartsWith("${", StringComparison.Ordinal) && reg.EndsWith('}'))
        {
            var inner = reg[2..^1];
            if (normalCap is not null && inner.Equals(normalCap, StringComparison.OrdinalIgnoreCase))
            {
                hitNormalCap = true;
            }
            else if (viewCap is not null && inner.Equals(viewCap, StringComparison.OrdinalIgnoreCase))
            {
                hitViewCap = true;
            }
            else if (!inner.Equals(albedoCap, StringComparison.OrdinalIgnoreCase) && !tempVars.Contains(inner))
            {
                discoveredTemps.Add(inner);
            }
            baseIdent = ToRegIdent(inner);
        }
        else if (reg.Equals("v0", StringComparison.OrdinalIgnoreCase))
        {
            baseIdent = "v0";
        }
        else if (reg.Equals("v1", StringComparison.OrdinalIgnoreCase))
        {
            baseIdent = "v1";
        }
        else if (reg.StartsWith('r') || reg.StartsWith('R'))
        {
            discoveredTemps.Add(reg.ToLowerInvariant());
            baseIdent = ToRegIdent(reg.ToLowerInvariant());
        }
        else
        {
            error = $"Unsupported source register `{reg}`";
            return false;
        }

        var sbSwz = new StringBuilder(width);
        foreach (var sIdx in slotIndices)
        {
            sbSwz.Append(rawSwz.Length == 1 ? rawSwz[0] : rawSwz[Math.Min(sIdx, rawSwz.Length - 1)]);
        }

        var res = $"{baseIdent}.{sbSwz}";
        if (absWrap) res = $"abs({res})";
        if (negPrefix) res = $"(-{res})";
        expr = res;
        return true;
    }

    private static string FormatDxbcScalarLiteral(string token, bool negate)
    {
        if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (uint.TryParse(token[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexVal))
            {
                var baseLit = $"asfloat(0x{hexVal:x8}u)";
                return negate ? $"(-{baseLit})" : baseLit;
            }
        }
        if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
        {
            if (negate) num = -num;
            return FormatFloatLiteral(num);
        }
        return "0.0f";
    }

    private static string FormatFloatLiteral(double v)
    {
        if (v == 0.0) return "0.0f";
        var s = v.ToString("G9", CultureInfo.InvariantCulture);
        if (!s.Contains('.') && !s.Contains('e') && !s.Contains('E'))
        {
            s += ".0";
        }
        return s + "f";
    }

    private static bool TryParseFirstIntLiteral(string raw, out int val)
    {
        val = 0;
        var m = LiteralOperandRegex.Match(raw.Trim());
        if (!m.Success) return false;
        var first = m.Groups["args"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        return first is not null && int.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
    }

    private static bool TryParseTextureOperand(string raw, out int slot, out string swz)
    {
        slot = -1;
        swz = "xyzw";
        var m = Regex.Match(raw.Trim(), @"^t(?<slot>\d+)(?:\.(?<swz>[xyzwrgba]{1,4}))?$", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups["slot"].Value, out slot)) return false;
        swz = m.Groups["swz"].Success ? NormalizeSwizzle(m.Groups["swz"].Value) : "xyzw";
        return true;
    }

    private static bool IsCapturePair(string opA, string opB, string cap1, string cap2)
    {
        var aM = OperandRegRegex.Match(opA.Trim());
        var bM = OperandRegRegex.Match(opB.Trim());
        if (!aM.Success || !bM.Success) return false;
        var ra = aM.Groups["reg"].Value;
        var rb = bM.Groups["reg"].Value;
        var c1 = "${" + cap1 + "}";
        var c2 = "${" + cap2 + "}";
        return (ra.Equals(c1, StringComparison.OrdinalIgnoreCase) && rb.Equals(c2, StringComparison.OrdinalIgnoreCase))
               || (ra.Equals(c2, StringComparison.OrdinalIgnoreCase) && rb.Equals(c1, StringComparison.OrdinalIgnoreCase));
    }

    private static int[] MaskToSlotIndices(string dstMask)
    {
        var arr = new int[dstMask.Length];
        for (var i = 0; i < dstMask.Length; i++)
        {
            arr[i] = dstMask[i] switch
            {
                'x' or 'r' => 0,
                'y' or 'g' => 1,
                'z' or 'b' => 2,
                _ => 3
            };
        }
        return arr;
    }

    private static string ApplySwizzleByMask(string expr, string swz, string dstMask)
    {
        var indices = MaskToSlotIndices(dstMask);
        var sb = new StringBuilder(indices.Length);
        foreach (var sIdx in indices)
        {
            sb.Append(swz.Length == 1 ? swz[0] : swz[Math.Min(sIdx, swz.Length - 1)]);
        }
        return $"({expr}).{sb}";
    }

    private static void EmitAssign(StringBuilder sb, int indent, string dstName, string dstMask, string rhs, bool saturate)
    {
        var val = saturate ? $"saturate({rhs})" : rhs;
        AppendIndented(sb, indent, $"{dstName}.{dstMask} = {val};");
    }

    private static void AppendIndented(StringBuilder sb, int indent, string line)
    {
        for (var i = 0; i < indent; i++) sb.Append("    ");
        sb.AppendLine(line);
    }

    private static string WrapFloatVec(List<string> comps) =>
        comps.Count == 1 ? comps[0] : $"float{comps.Count}({string.Join(", ", comps)})";

    private static string ZeroFloatVec(int width) =>
        width == 1 ? "0.0f" : $"float{width}({string.Join(", ", Enumerable.Repeat("0.0f", width))})";

    private static string NormalizeSwizzle(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "xyzw";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            sb.Append(char.ToLowerInvariant(ch) switch
            {
                'r' or 'x' => 'x',
                'g' or 'y' => 'y',
                'b' or 'z' => 'z',
                _ => 'w'
            });
        }
        return sb.ToString();
    }

    private static string ToRegIdent(string name) => "pb_r_" + Regex.Replace(name, @"[^A-Za-z0-9_]", "_");

    private static List<string> SplitOperands(string argPart)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(argPart)) return list;
        var depth = 0;
        var start = 0;
        for (var i = 0; i < argPart.Length; i++)
        {
            var c = argPart[i];
            if (c == '(' || c == '{') depth++;
            else if (c == ')' || c == '}') { if (depth > 0) depth--; }
            else if (c == ',' && depth == 0)
            {
                var tok = argPart[start..i].Trim();
                if (tok.Length > 0) list.Add(tok);
                start = i + 1;
            }
        }
        var last = argPart[start..].Trim();
        if (last.Length > 0) list.Add(last);
        return list;
    }
}
