using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.ConverterV4.Reflection;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

internal sealed record TexUvStOverrideSpec(
    int TexSlot,
    int CondSlot,
    int CondComp,
    string CondOp,
    double CondVal,
    int UvIniSlot);

internal sealed record TexMaskOverrideSpec(
    int TexSlot,
    int CondSlot,
    int CondComp,
    string CondOp,
    double CondVal,
    int SrcComp);

internal sealed record ExtractedPsOutputEpilogue(
    string RelativePackagePath,
    byte[] DxilpUtf8Bytes,
    IReadOnlySet<int> ReferencedIniParamSlots,
    IReadOnlySet<string> ReferencedIniParamKeys,
    int GuardedUntintedBranchCount,
    bool IsPremultiplied);

/// <summary>
/// Extracts portable <c>SV_Target0</c> output-recolor / post-tint epilogues from pruned
/// <see cref="HlslSemanticCategory.GameCbCoupledEffect"/> 3Dmigoto-dumped DX11 Pixel Shaders,
/// compiles the sliced pure math function with DXC (<c>-T ps_6_0 -O3</c>), and normalizes its
/// disassembled SSA instructions into a deterministic <c>PB_DXIL_EPILOGUE_V1</c> (<c>.dxilp</c>) patch.
/// </summary>
internal static class PsOutputEpilogueExtractor
{
    private static readonly Regex MainSignatureRegex = new(
        @"\bvoid\s+main\s*\((?<params>[^)]*)\)\s*\{",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex OutTargetParamRegex = new(
        @"\bout\s+float4\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*:\s*SV_Target0?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TopFunctionHeaderRegex = new(
        @"\b(?<ret>float(?:[1-4](?:x[1-4])?)?|int[1-4]?|uint[1-4]?|bool[1-4]?)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\((?<args>[^)]*)\)\s*\{",
        RegexOptions.Compiled);

    private static readonly Regex ForbiddenEngineSymbolRegex = new(
        @"\b(?:cb\d+|icb|t(?:[0-9]|[1-9][0-9]|1[01][0-9])|s\d+(?:_s)?|v\d+|w\d+|bitmask|uiDest|fDest)\b",
        RegexOptions.Compiled);

    private static readonly Regex IniParamsAliasDeclRegex = new(
        @"^float4\s+(?<var>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*IniParams\s*(?:\.\s*Load\s*\(\s*(?:int2\s*\(\s*(?<idx>\d+)\s*,\s*0\s*\)|(?<idx2>\d+))\s*\)|\[\s*(?<idx3>\d+)\s*\])\s*;$",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex IniParamsLoadSlotRegex = new(
        @"\bIniParams\s*(?:\.\s*Load\s*\(\s*(?:int2\s*\(\s*(?<idx>\d+)\s*,\s*0\s*\)|(?<idx2>\d+))\s*\)|\[\s*(?<idx3>\d+)\s*\])",
        RegexOptions.Compiled);

    private static readonly Regex IdentifierTokenRegex = new(
        @"(?<![.\w])([A-Za-z_][A-Za-z0-9_]*)\b",
        RegexOptions.Compiled);

    private static readonly Regex SwizzleAccessRegex = new(
        @"\b(?<ident>[A-Za-z_][A-Za-z0-9_]*)\s*\.\s*(?<swiz>[xyzwrgba]+)\b",
        RegexOptions.Compiled);

    private static readonly Regex RegTexSampleStmtRegex = new(
        @"^(?<reg>[A-Za-z_][A-Za-z0-9_]*)(?:\.(?:xyzw|rgba))?\s*=\s*t(?<slot>\d+)\.Sample\s*\([^;]+\)(?:\.(?:xyzw|rgba))?\s*;$",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex DirectAliasTexSampleStmtRegex = new(
        @"^float4\s+(?<var>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*t(?<slot>\d+)\.Sample\s*\([^;]+\)(?:\.(?:xyzw|rgba))?\s*;$",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex Float4RegAliasDeclRegex = new(
        @"^float4\s+(?<var>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<src>[A-Za-z_][A-Za-z0-9_]*)(?:\.(?:xyzw|rgba))?\s*;$",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex UvTernaryDeclRegex = new(
        @"^float4\s+(?<uvVar>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<cond>[^?]+?)\s*\?\s*(?<trueExpr>[^:]+?)\s*:\s*(?<falseExpr>[^;]+?)\s*;$",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex CbufferElementExprRegex = new(
        @"^cb\d+\s*\[\s*\d+\s*\]$",
        RegexOptions.Compiled);

    private static readonly Regex AnyTexSampleRegex = new(
        @"\bt(?<slot>\d+)\.Sample\s*\(",
        RegexOptions.Compiled);

    private static readonly Regex IcbDotMaskStmtRegex = new(
        @"^(?<reg>[A-Za-z_][A-Za-z0-9_]*)\.(?<comp>[xyzwrgba])\s*=\s*dot\s*\(\s*(?<src>[A-Za-z_][A-Za-z0-9_]*)(?:\.(?:xyzw|rgba))?\s*,\s*icb\s*\[[^\]]+\](?:\.(?:xyzw|rgba))?\s*\)\s*;$",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex DxilLoadInputRegex = new(
        @"^(?<lhs>%[A-Za-z0-9_.]+)\s*=\s*call\s+float\s+@dx\.op\.loadInput\.f32\(\s*i32\s+4\s*,\s*i32\s+(?<sig>\d+)\s*,\s*i32\s+0\s*,\s*i8\s+(?<col>[0-3])\b",
        RegexOptions.Compiled);

    private static readonly Regex DxilCreateHandleRegex = new(
        @"^(?<lhs>%[A-Za-z0-9_.]+)\s*=\s*call\s+%dx\.types\.Handle\s+@dx\.op\.createHandle\(\s*i32\s+57\s*,\s*i8\s+0\s*,\s*i32\s+\d+\s*,\s*i32\s+120\b",
        RegexOptions.Compiled);

    private static readonly Regex DxilStoreOutputRegex = new(
        @"^call\s+void\s+@dx\.op\.storeOutput\.f32\(\s*i32\s+5\s*,\s*i32\s+0\s*,\s*i32\s+0\s*,\s*i8\s+(?<col>[0-3])\s*,\s*float\s+(?<val>[^)\r\n,]+)\)",
        RegexOptions.Compiled);

    private static readonly Regex DxilIniParamsLoadRegex = new(
        @"^(?<lhs>%[A-Za-z0-9_.]+)\s*=\s*call\s+%dx\.types\.ResRet\.f32\s+@dx\.op\.bufferLoad\.f32\(\s*i32\s+68\s*,\s*%dx\.types\.Handle\s+\S+\s*,\s*i32\s+(?<slot>\d+)\b",
        RegexOptions.Compiled);

    private static readonly Regex DxilResExtractRegex = new(
        @"\bextractvalue\s+%dx\.types\.ResRet\.f32\s+(?<src>%[A-Za-z0-9_.]+)\s*,\s*(?<comp>[0-3])\b",
        RegexOptions.Compiled);

    private static readonly Regex SsaIdentifierRegex = new(
        @"%(?<id>[A-Za-z0-9_.]+)",
        RegexOptions.Compiled);

    private static readonly HashSet<string> HlslBuiltinKeywords = new(StringComparer.Ordinal)
    {
        "float", "float2", "float3", "float4", "float2x2", "float3x3", "float4x4",
        "int", "int2", "int3", "int4", "uint", "uint2", "uint3", "uint4", "bool",
        "true", "false", "if", "else", "return", "IniParams", "Load",
        "abs", "acos", "all", "any", "asin", "atan", "atan2", "ceil", "clamp", "cos",
        "cosh", "cross", "degrees", "determinant", "distance", "dot", "exp", "exp2",
        "floor", "fmod", "frac", "ldexp", "length", "lerp", "log", "log10", "log2",
        "mad", "max", "min", "mul", "normalize", "pow", "radians", "rcp", "reflect",
        "refract", "round", "rsqrt", "saturate", "sign", "sin", "sincos", "sinh",
        "smoothstep", "sqrt", "step", "tan", "tanh", "transpose", "trunc"
    };

    public static ExtractedPsOutputEpilogue? TryExtract(
        string hlslSourceText,
        string sourceVfsPath) =>
        TryExtract(hlslSourceText, sourceVfsPath, out _);

    public static ExtractedPsOutputEpilogue? TryExtract(
        string hlslSourceText,
        string sourceVfsPath,
        out string? rejectReason)
    {
        rejectReason = null;
        if (string.IsNullOrWhiteSpace(hlslSourceText) || !DxcCompilerInterop.IsAvailable)
        {
            rejectReason = $"empty={string.IsNullOrWhiteSpace(hlslSourceText)}, dxcAvail={DxcCompilerInterop.IsAvailable}";
            return null;
        }

        var clean = StripComments(hlslSourceText);
        var mainMatch = MainSignatureRegex.Match(clean);
        if (!mainMatch.Success)
        {
            rejectReason = "no void main(...)";
            return null;
        }

        var outParamMatch = OutTargetParamRegex.Match(mainMatch.Groups["params"].Value);
        if (!outParamMatch.Success)
        {
            rejectReason = "no out float4 SV_Target0";
            return null;
        }
        var outVar = outParamMatch.Groups["name"].Value;

        var mainOpenBrace = mainMatch.Index + mainMatch.Length - 1;
        var mainCloseBrace = FindMatchingBrace(clean, mainOpenBrace);
        if (mainCloseBrace < 0)
        {
            rejectReason = "unbalanced main brace";
            return null;
        }

        // 1. Collect pure helper functions declared before `main`.
        var preamble = clean[..mainMatch.Index];
        var pureHelpers = ExtractPureHelperFunctions(preamble);

        // 2. Split `main` body into top-level statements (merging adjacent `if ...` + `else if ...` + `else ...`).
        var mainBody = clean[(mainOpenBrace + 1)..mainCloseBrace];
        var stmts = SplitAndMergeTopLevelStatements(mainBody);
        if (stmts.Count < 2)
        {
            return null;
        }

        // 3. Collect immutable `float4 alias = IniParams.Load(int2(K, 0));` and `float4 art = tK.Sample(...)` local declarations in `main`.
        var aliasSlots = CollectImmutableIniParamsAliases(stmts);
        var texSampleAliases = CollectImmutableTextureSampleAliases(stmts);

        // 4. Locate the final RGB write to `<outVar>.xyz` / `<outVar>.rgb` / `<outVar>`.
        var outRgbIdx = -1;
        string? targetReg = null;
        var isPremultiplied = false;
        for (var i = stmts.Count - 1; i >= 0; i--)
        {
            var s = stmts[i].Trim();
            if (s.Equals("return;", StringComparison.Ordinal))
            {
                continue;
            }

            if (TryMatchFinalOutRgbWrite(s, outVar, out targetReg, out isPremultiplied))
            {
                outRgbIdx = i;
                break;
            }
        }

        if (outRgbIdx <= 0 || string.IsNullOrEmpty(targetReg))
        {
            rejectReason = $"no final outRgb write (stmts={stmts.Count}, last={(stmts.Count > 0 ? stmts[^1] : "<none>")})";
            return null;
        }

        // Ensure no statement after `outRgbIdx` alters `<outVar>.xyz`.
        for (var k = outRgbIdx + 1; k < stmts.Count; k++)
        {
            var tail = stmts[k].Trim();
            if (tail.StartsWith($"{outVar}.x", StringComparison.Ordinal)
                || tail.StartsWith($"{outVar}.y", StringComparison.Ordinal)
                || tail.StartsWith($"{outVar}.z", StringComparison.Ordinal)
                || tail.StartsWith($"{outVar} =", StringComparison.Ordinal))
            {
                return null;
            }
        }

        // 5. Walk backwards from `outRgbIdx - 1` collecting pure portable statements mutating `targetReg`.
        var sliced = new List<string>();
        var referencedSlots = new SortedSet<int>();
        var usedAliases = new HashSet<string>(StringComparer.Ordinal);
        var usedTexAliases = new HashSet<string>(StringComparer.Ordinal);
        var guardedUntintedCount = 0;

        for (var i = outRgbIdx - 1; i >= 0; i--)
        {
            var s = stmts[i].Trim();
            if (string.IsNullOrEmpty(s))
            {
                continue;
            }

            var aliasDeclMatch = IniParamsAliasDeclRegex.Match(s);
            if (aliasDeclMatch.Success && aliasSlots.ContainsKey(aliasDeclMatch.Groups["var"].Value))
            {
                continue;
            }

            var texAliasDeclMatch = Float4RegAliasDeclRegex.Match(s);
            if (texAliasDeclMatch.Success && texSampleAliases.ContainsKey(texAliasDeclMatch.Groups["var"].Value))
            {
                continue;
            }

            var directTexAliasMatch = DirectAliasTexSampleStmtRegex.Match(s);
            if (directTexAliasMatch.Success && texSampleAliases.ContainsKey(directTexAliasMatch.Groups["var"].Value))
            {
                continue;
            }

            if (s.StartsWith("if", StringComparison.Ordinal) && (s.Length == 2 || !char.IsLetterOrDigit(s[2])))
            {
                if (TryNormalizePortableIfChain(
                        s,
                        targetReg,
                        aliasSlots,
                        texSampleAliases,
                        pureHelpers,
                        out var normalizedIf,
                        out var branchSlots,
                        out var branchAliases,
                        out var branchTexAliases,
                        out var branchGuardedCount))
                {
                    sliced.Add(normalizedIf);
                    foreach (var sl in branchSlots) referencedSlots.Add(sl);
                    foreach (var al in branchAliases) usedAliases.Add(al);
                    foreach (var tal in branchTexAliases) usedTexAliases.Add(tal);
                    guardedUntintedCount += branchGuardedCount;
                    continue;
                }
                break;
            }

            if (TryNormalizePortableRegAssignment(
                    s,
                    targetReg,
                    aliasSlots,
                    texSampleAliases,
                    pureHelpers,
                    out var normalizedAssign,
                    out var assignSlots,
                    out var assignAliases,
                    out var assignTexAliases))
            {
                sliced.Add(normalizedAssign);
                foreach (var sl in assignSlots) referencedSlots.Add(sl);
                foreach (var al in assignAliases) usedAliases.Add(al);
                foreach (var tal in assignTexAliases) usedTexAliases.Add(tal);
                continue;
            }

            // First statement touching cb0/cb1/engine temporaries marks the exact end of the original game dump.
            break;
        }

        if (sliced.Count == 0)
        {
            rejectReason = $"sliced.Count==0 at outRgbIdx={outRgbIdx}, prevStmt={stmts[outRgbIdx - 1]}";
            return null;
        }

        sliced.Reverse();

        // 5b. Extract mid-shader UV scale/offset overrides (`IniParams[uvSlot]` vs `cbB[idx]`) and single-channel texture mask overrides (`r.x = art.w`).
        var midShaderIniKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uvOverrides = ExtractMidShaderTexUvStOverrides(stmts, outRgbIdx, aliasSlots, referencedSlots, midShaderIniKeys);
        var maskOverrides = ExtractMidShaderTexMaskOverrides(stmts, outRgbIdx, aliasSlots, texSampleAliases, referencedSlots, midShaderIniKeys);
        guardedUntintedCount += usedTexAliases.Count + uvOverrides.Count + maskOverrides.Count;

        // 6. Synthesize self-contained wrapper HLSL and compile with DXC `-T ps_6_0 -O3`.
        var usedTexSlots = usedTexAliases
            .Select(a => texSampleAliases[a].TexSlot)
            .Distinct()
            .OrderBy(x => x)
            .ToList();
        var texSlotByInputSig = new Dictionary<int, int>();
        var mainSigParams = new List<string> { "nointerpolation float4 __pb_in : TEXCOORD0" };
        for (var idx = 0; idx < usedTexSlots.Count; idx++)
        {
            var sigId = idx + 1;
            var tSlot = usedTexSlots[idx];
            texSlotByInputSig[sigId] = tSlot;
            mainSigParams.Add($"nointerpolation float4 __pb_tex_{tSlot} : TEXCOORD{sigId}");
        }

        var wrapperSb = new StringBuilder();
        wrapperSb.AppendLine("Buffer<float4> __PbIniParamsBuf : register(t120);");
        wrapperSb.AppendLine("float4 __PbIniLoad(int idx) { return __PbIniParamsBuf.Load(idx); }");
        wrapperSb.AppendLine("float4 __PbIniLoad(int2 loc) { return __PbIniParamsBuf.Load(loc.x); }");
        wrapperSb.AppendLine();

        foreach (var helper in pureHelpers.Values)
        {
            wrapperSb.AppendLine(RewriteHelperIniParamsCalls(helper));
            wrapperSb.AppendLine();
        }

        wrapperSb.AppendLine($"float4 main({string.Join(", ", mainSigParams)}) : SV_Target0");
        wrapperSb.AppendLine("{");
        wrapperSb.AppendLine($"    float4 {targetReg} = __pb_in;");
        foreach (var tal in usedTexAliases.OrderBy(x => x, StringComparer.Ordinal))
        {
            var tSlot = texSampleAliases[tal].TexSlot;
            wrapperSb.AppendLine($"    float4 {tal} = __pb_tex_{tSlot};");
        }
        foreach (var sl in referencedSlots)
        {
            wrapperSb.AppendLine($"    float4 __pb_ip_{sl} = __PbIniParamsBuf.Load({sl});");
        }
        foreach (var aliasName in usedAliases.OrderBy(x => x, StringComparer.Ordinal))
        {
            var slot = aliasSlots[aliasName];
            referencedSlots.Add(slot);
            wrapperSb.AppendLine($"    float4 {aliasName} = __pb_ip_{slot};");
        }
        foreach (var stmt in sliced)
        {
            wrapperSb.AppendLine("    " + RewriteMainIniParamsCalls(stmt));
        }
        wrapperSb.AppendLine($"    return float4({targetReg}.xyz, __pb_in.w);");
        wrapperSb.AppendLine("}");

        var wrapperBytes = Encoding.UTF8.GetBytes(wrapperSb.ToString());
        var compiled = DxcCompilerInterop.CompileToSm6(wrapperBytes, sourceVfsPath, HlslStageKind.Pixel);
        if (!compiled.Succeeded || compiled.DxilBytecode is not { Length: > 0 })
        {
            rejectReason = $"compile failed: {compiled.Diagnostics}\n---WRAPPER---\n{wrapperSb}";
            return null;
        }

        if (!DxcCompilerInterop.TryDisassembleDxil(compiled.DxilBytecode, out var disasm, out var disasmDiag))
        {
            rejectReason = $"disassemble failed: {disasmDiag}";
            return null;
        }

        if (!TryBuildDxilpFromDisassembly(
                disasm,
                isPremultiplied,
                texSlotByInputSig,
                uvOverrides,
                maskOverrides,
                out var dxilpText,
                out var referencedKeys,
                out var buildDiag))
        {
            rejectReason = $"TryBuildDxilp failed: {buildDiag}\n---DISASM---\n{disasm}";
            return null;
        }

        foreach (var mk in midShaderIniKeys)
        {
            referencedKeys.Add(mk);
        }

        if (referencedKeys.Count == 0 && referencedSlots.Count > 0)
        {
            foreach (var sl in referencedSlots)
            {
                referencedKeys.Add($"x{sl}");
                referencedKeys.Add($"y{sl}");
                referencedKeys.Add($"z{sl}");
                referencedKeys.Add($"w{sl}");
            }
        }

        var dxilpBytes = Encoding.UTF8.GetBytes(dxilpText);
        var shaHex = Convert.ToHexString(SHA256.HashData(dxilpBytes))[..8].ToLowerInvariant();
        var relPath = $"shaders/pb_epilogue_{shaHex}.dxilp";

        return new ExtractedPsOutputEpilogue(
            RelativePackagePath: relPath,
            DxilpUtf8Bytes: dxilpBytes,
            ReferencedIniParamSlots: referencedSlots,
            ReferencedIniParamKeys: referencedKeys,
            GuardedUntintedBranchCount: guardedUntintedCount,
            IsPremultiplied: isPremultiplied);
    }

    private static bool TryBuildDxilpFromDisassembly(
        string disasm,
        bool isPremultiplied,
        IReadOnlyDictionary<int, int> texSlotByInputSig,
        IReadOnlyList<TexUvStOverrideSpec> uvOverrides,
        IReadOnlyList<TexMaskOverrideSpec> maskOverrides,
        out string dxilpText,
        out HashSet<string> referencedIniParamKeys,
        out string? failReason)
    {
        dxilpText = string.Empty;
        failReason = null;
        referencedIniParamKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loadSlotBySsa = new Dictionary<string, int>(StringComparer.Ordinal);
        var declares = new List<string>();
        var bodyLines = new List<string>();
        var ssaReplacement = new Dictionary<string, string>(StringComparer.Ordinal);
        var outChannels = new string?[] { null, null, null, null };
        var usesIniParams = uvOverrides.Count > 0 || maskOverrides.Count > 0;
        var inMain = false;

        foreach (var rawLine in disasm.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';'))
            {
                continue;
            }

            if (!inMain)
            {
                if (trimmed.StartsWith("declare ", StringComparison.Ordinal))
                {
                    if (!trimmed.Contains("@dx.op.loadInput.", StringComparison.Ordinal)
                        && !trimmed.Contains("@dx.op.storeOutput.", StringComparison.Ordinal)
                        && !trimmed.Contains("@dx.op.createHandle(", StringComparison.Ordinal)
                        && !trimmed.Contains("@dx.op.createHandleFromBinding(", StringComparison.Ordinal)
                        && !trimmed.Contains("@dx.op.annotateHandle(", StringComparison.Ordinal))
                    {
                        // Strip trailing `#N` attribute group ref so target DXIL containers never collide on `#0`/`#1`.
                        var cleanDecl = Regex.Replace(trimmed, @"\s+#\d+\s*$", " nounwind readnone");
                        if (cleanDecl.Contains("@dx.op.bufferLoad.", StringComparison.Ordinal))
                        {
                            cleanDecl = Regex.Replace(trimmed, @"\s+#\d+\s*$", " nounwind readonly");
                        }
                        declares.Add(cleanDecl);
                    }
                }
                else if (trimmed.StartsWith("define void @main(", StringComparison.Ordinal) && trimmed.EndsWith('{'))
                {
                    inMain = true;
                }
                continue;
            }

            if (trimmed == "}")
            {
                inMain = false;
                continue;
            }

            if (trimmed == "ret void")
            {
                continue;
            }

            if (trimmed == "entry:" && bodyLines.Count == 0 && ssaReplacement.Count == 0)
            {
                continue;
            }

            // Reject unexpected multi-block control flow (`br `, `switch `, `phi `, or non-entry labels).
            if (trimmed.StartsWith("br ", StringComparison.Ordinal)
                || trimmed.StartsWith("switch ", StringComparison.Ordinal)
                || trimmed.Contains(" = phi ", StringComparison.Ordinal)
                || (trimmed.EndsWith(':') && !trimmed.Contains('=')))
            {
                failReason = $"multi-block line: {trimmed}";
                return false;
            }

            var loadM = DxilLoadInputRegex.Match(trimmed);
            if (loadM.Success)
            {
                var sig = int.Parse(loadM.Groups["sig"].Value, CultureInfo.InvariantCulture);
                var col = int.Parse(loadM.Groups["col"].Value, CultureInfo.InvariantCulture);
                if (sig == 0)
                {
                    ssaReplacement[loadM.Groups["lhs"].Value] = col switch
                    {
                        0 => "${in_r}",
                        1 => "${in_g}",
                        2 => "${in_b}",
                        _ => "${in_a}"
                    };
                }
                else if (texSlotByInputSig.TryGetValue(sig, out var tSlot))
                {
                    var ch = col switch
                    {
                        0 => 'r',
                        1 => 'g',
                        2 => 'b',
                        _ => 'a'
                    };
                    ssaReplacement[loadM.Groups["lhs"].Value] = $"${{tex{tSlot}_{ch}}}";
                }
                else
                {
                    failReason = $"unexpected loadInput sigId {sig}";
                    return false;
                }
                continue;
            }

            var handleM = DxilCreateHandleRegex.Match(trimmed);
            if (handleM.Success)
            {
                ssaReplacement[handleM.Groups["lhs"].Value] = "${iniparams_handle}";
                usesIniParams = true;
                continue;
            }

            var storeM = DxilStoreOutputRegex.Match(trimmed);
            if (storeM.Success)
            {
                var col = int.Parse(storeM.Groups["col"].Value, CultureInfo.InvariantCulture);
                var rawVal = storeM.Groups["val"].Value.Trim();
                outChannels[col] = RewriteSsaTokens(rawVal, ssaReplacement);
                continue;
            }

            // Strip trailing `, !dbg !N` metadata if any.
            var noDbg = Regex.Replace(trimmed, @",\s*![A-Za-z0-9_.]+\s+!\d+", string.Empty);
            var iniLoadM = DxilIniParamsLoadRegex.Match(noDbg);
            if (iniLoadM.Success
                && int.TryParse(iniLoadM.Groups["slot"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var iniSlot))
            {
                loadSlotBySsa[iniLoadM.Groups["lhs"].Value] = iniSlot;
            }
            var extM = DxilResExtractRegex.Match(noDbg);
            if (extM.Success
                && loadSlotBySsa.TryGetValue(extM.Groups["src"].Value, out var extSlot)
                && int.TryParse(extM.Groups["comp"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var extComp))
            {
                var compPrefix = extComp switch
                {
                    0 => 'x',
                    1 => 'y',
                    2 => 'z',
                    _ => 'w'
                };
                referencedIniParamKeys.Add($"{compPrefix}{extSlot}");
            }
            bodyLines.Add(RewriteSsaTokens(noDbg, ssaReplacement));
        }

        if (outChannels[0] is null || outChannels[1] is null || outChannels[2] is null)
        {
            failReason = $"missing storeOutput channels ({outChannels[0]}, {outChannels[1]}, {outChannels[2]})";
            return false;
        }

        var allTexSlots = new SortedSet<int>(texSlotByInputSig.Values);
        foreach (var uv in uvOverrides) allTexSlots.Add(uv.TexSlot);
        foreach (var mk in maskOverrides) allTexSlots.Add(mk.TexSlot);

        var sb = new StringBuilder();
        sb.AppendLine("; PB_DXIL_EPILOGUE_V1");
        sb.AppendLine($"uses_iniparams_buffer = {(usesIniParams ? "1" : "0")}");
        sb.AppendLine($"space = {(isPremultiplied ? "auto_unpremultiply" : "direct")}");
        foreach (var ts in allTexSlots)
        {
            sb.AppendLine($"tex_sample_slot = {ts}");
        }
        foreach (var uv in uvOverrides)
        {
            sb.AppendLine(
                $"tex_uv_st_override = slot={uv.TexSlot}, cond_slot={uv.CondSlot}, cond_comp={uv.CondComp}, cond_op={uv.CondOp}, cond_val={FormatLlvmFloatLiteral(uv.CondVal)}, uv_slot={uv.UvIniSlot}");
        }
        foreach (var mk in maskOverrides)
        {
            sb.AppendLine(
                $"tex_mask_override = slot={mk.TexSlot}, cond_slot={mk.CondSlot}, cond_comp={mk.CondComp}, cond_op={mk.CondOp}, cond_val={FormatLlvmFloatLiteral(mk.CondVal)}, src_comp={mk.SrcComp}");
        }
        foreach (var d in declares.Distinct(StringComparer.Ordinal))
        {
            sb.AppendLine($"declare = {d}");
        }
        sb.AppendLine($"out_r = {outChannels[0]}");
        sb.AppendLine($"out_g = {outChannels[1]}");
        sb.AppendLine($"out_b = {outChannels[2]}");
        sb.AppendLine($"out_a = {outChannels[3] ?? "${in_a}"}");
        sb.AppendLine("[Body]");
        foreach (var b in bodyLines)
        {
            sb.AppendLine(b);
        }

        dxilpText = sb.ToString();
        return true;
    }

    private static string RewriteHelperIniParamsCalls(string hlslFragment)
    {
        var s = Regex.Replace(hlslFragment, @"\bIniParams\s*\.\s*Load\s*\(", "__PbIniLoad(");
        s = Regex.Replace(s, @"\bIniParams\s*\[", "__PbIniParamsBuf[");
        return s;
    }

    private static string RewriteMainIniParamsCalls(string hlslFragment)
    {
        var s = IniParamsLoadSlotRegex.Replace(hlslFragment, m =>
        {
            var slotStr = m.Groups["idx"].Success ? m.Groups["idx"].Value
                : m.Groups["idx2"].Success ? m.Groups["idx2"].Value
                : m.Groups["idx3"].Value;
            return $"__pb_ip_{slotStr}";
        });
        return RewriteHelperIniParamsCalls(s);
    }

    private static string RewriteSsaTokens(string line, IReadOnlyDictionary<string, string> ssaReplacement)
    {
        return SsaIdentifierRegex.Replace(line, m =>
        {
            var id = m.Groups["id"].Value;
            if (id.StartsWith("dx.", StringComparison.Ordinal))
            {
                return m.Value;
            }
            if (ssaReplacement.TryGetValue(m.Value, out var mapped))
            {
                return mapped;
            }
            var safe = id.Replace('.', '_');
            return $"%pb_ep_{safe}";
        });
    }

    private static Dictionary<string, string> ExtractPureHelperFunctions(string preamble)
    {
        var helpers = new Dictionary<string, string>(StringComparer.Ordinal);
        var pos = 0;
        while (pos < preamble.Length)
        {
            var m = TopFunctionHeaderRegex.Match(preamble, pos);
            if (!m.Success)
            {
                break;
            }
            var openBrace = m.Index + m.Length - 1;
            var closeBrace = FindMatchingBrace(preamble, openBrace);
            if (closeBrace < 0)
            {
                break;
            }
            var fnName = m.Groups["name"].Value;
            var fullFn = preamble[m.Index..(closeBrace + 1)];
            if (!fnName.Equals("main", StringComparison.Ordinal)
                && !ForbiddenEngineSymbolRegex.IsMatch(fullFn))
            {
                helpers[fnName] = fullFn;
            }
            pos = closeBrace + 1;
        }
        return helpers;
    }

    private static Dictionary<string, int> CollectImmutableIniParamsAliases(IReadOnlyList<string> stmts)
    {
        var candidates = new Dictionary<string, int>(StringComparer.Ordinal);
        var declIndices = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < stmts.Count; i++)
        {
            var m = IniParamsAliasDeclRegex.Match(stmts[i].Trim());
            if (!m.Success)
            {
                continue;
            }
            var varName = m.Groups["var"].Value;
            var slotStr = m.Groups["idx"].Success ? m.Groups["idx"].Value
                : m.Groups["idx2"].Success ? m.Groups["idx2"].Value
                : m.Groups["idx3"].Value;
            if (int.TryParse(slotStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var slot))
            {
                candidates[varName] = slot;
                declIndices[varName] = i;
            }
        }

        // Disqualify any candidate variable that is reassigned elsewhere in `main`.
        foreach (var varName in candidates.Keys.ToList())
        {
            var reassignRegex = new Regex($@"\b{Regex.Escape(varName)}(?:\.[xyzwrgba]+)?\s*=(?!=)", RegexOptions.Compiled);
            for (var i = 0; i < stmts.Count; i++)
            {
                if (i == declIndices[varName])
                {
                    continue;
                }
                if (reassignRegex.IsMatch(stmts[i]))
                {
                    candidates.Remove(varName);
                    break;
                }
            }
        }

        return candidates;
    }

    private static Dictionary<string, (int TexSlot, int SampleStmtIndex, string SampleReg)> CollectImmutableTextureSampleAliases(
        IReadOnlyList<string> stmts)
    {
        var candidates = new Dictionary<string, (int TexSlot, int SampleStmtIndex, string SampleReg)>(StringComparer.Ordinal);
        var declIndices = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var i = 0; i < stmts.Count; i++)
        {
            var cur = stmts[i].Trim();
            var directM = DirectAliasTexSampleStmtRegex.Match(cur);
            if (directM.Success
                && int.TryParse(directM.Groups["slot"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dSlot))
            {
                var varName = directM.Groups["var"].Value;
                candidates[varName] = (dSlot, i, varName);
                declIndices[varName] = i;
                continue;
            }

            if (i > 0)
            {
                var aliasM = Float4RegAliasDeclRegex.Match(cur);
                if (aliasM.Success)
                {
                    var prevM = RegTexSampleStmtRegex.Match(stmts[i - 1].Trim());
                    if (prevM.Success
                        && prevM.Groups["reg"].Value.Equals(aliasM.Groups["src"].Value, StringComparison.Ordinal)
                        && int.TryParse(prevM.Groups["slot"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rSlot))
                    {
                        var varName = aliasM.Groups["var"].Value;
                        candidates[varName] = (rSlot, i - 1, prevM.Groups["reg"].Value);
                        declIndices[varName] = i;
                    }
                }
            }
        }

        foreach (var varName in candidates.Keys.ToList())
        {
            var reassignRegex = new Regex($@"\b{Regex.Escape(varName)}(?:\.[xyzwrgba]+)?\s*=(?!=)", RegexOptions.Compiled);
            for (var i = 0; i < stmts.Count; i++)
            {
                if (i == declIndices[varName])
                {
                    continue;
                }
                if (reassignRegex.IsMatch(stmts[i]))
                {
                    candidates.Remove(varName);
                    break;
                }
            }
        }

        return candidates;
    }

    private static List<TexUvStOverrideSpec> ExtractMidShaderTexUvStOverrides(
        IReadOnlyList<string> stmts,
        int outRgbIdx,
        IReadOnlyDictionary<string, int> aliasSlots,
        SortedSet<int> referencedSlots,
        HashSet<string> outKeys)
    {
        var results = new List<TexUvStOverrideSpec>();
        var seenTexSlots = new HashSet<int>();

        for (var i = 0; i < outRgbIdx; i++)
        {
            var m = UvTernaryDeclRegex.Match(stmts[i].Trim());
            if (!m.Success)
            {
                continue;
            }

            var uvVar = m.Groups["uvVar"].Value;
            var condRaw = m.Groups["cond"].Value.Trim();
            var trueExpr = m.Groups["trueExpr"].Value.Trim();
            var falseExpr = m.Groups["falseExpr"].Value.Trim();

            if (!TryParseSimpleIniParamComparison(condRaw, aliasSlots, out var condSlot, out var condComp, out var condOp, out var condVal))
            {
                continue;
            }

            int uvIniSlot;
            if (TryResolveWholeIniParamsSlot(trueExpr, aliasSlots, out var trueIniSlot)
                && CbufferElementExprRegex.IsMatch(falseExpr))
            {
                uvIniSlot = trueIniSlot;
            }
            else if (TryResolveWholeIniParamsSlot(falseExpr, aliasSlots, out var falseIniSlot)
                     && CbufferElementExprRegex.IsMatch(trueExpr))
            {
                uvIniSlot = falseIniSlot;
                condOp = InvertLlvmFcmpPredicate(condOp);
            }
            else
            {
                continue;
            }

            var uvEsc = Regex.Escape(uvVar);
            var stUseRegex = new Regex(
                $@"(?:\bv\d+\.[xyzwrgba]{{2}}\s*\*\s*{uvEsc}\.xy\s*\+\s*{uvEsc}\.zw|\b{uvEsc}\.xy\s*\*\s*v\d+\.[xyzwrgba]{{2}}\s*\+\s*{uvEsc}\.zw)\b",
                RegexOptions.Compiled);

            var useIdx = -1;
            for (var j = i + 1; j < outRgbIdx && j <= i + 6; j++)
            {
                if (stUseRegex.IsMatch(stmts[j]))
                {
                    useIdx = j;
                    break;
                }
            }
            if (useIdx < 0)
            {
                continue;
            }

            var targetTexSlot = -1;
            for (var s = useIdx; s < outRgbIdx && s <= useIdx + 36; s++)
            {
                var sm = AnyTexSampleRegex.Match(stmts[s]);
                if (sm.Success)
                {
                    if (int.TryParse(sm.Groups["slot"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSlot))
                    {
                        targetTexSlot = parsedSlot;
                    }
                    break;
                }
            }

            if (targetTexSlot < 0 || !seenTexSlots.Add(targetTexSlot))
            {
                continue;
            }

            referencedSlots.Add(condSlot);
            referencedSlots.Add(uvIniSlot);
            outKeys.Add($"{CompIndexToChar(condComp)}{condSlot}");
            outKeys.Add($"x{uvIniSlot}");
            outKeys.Add($"y{uvIniSlot}");
            outKeys.Add($"z{uvIniSlot}");
            outKeys.Add($"w{uvIniSlot}");

            results.Add(new TexUvStOverrideSpec(
                TexSlot: targetTexSlot,
                CondSlot: condSlot,
                CondComp: condComp,
                CondOp: condOp,
                CondVal: condVal,
                UvIniSlot: uvIniSlot));
        }

        return results;
    }

    private static List<TexMaskOverrideSpec> ExtractMidShaderTexMaskOverrides(
        IReadOnlyList<string> stmts,
        int outRgbIdx,
        IReadOnlyDictionary<string, int> aliasSlots,
        IReadOnlyDictionary<string, (int TexSlot, int SampleStmtIndex, string SampleReg)> texSampleAliases,
        SortedSet<int> referencedSlots,
        HashSet<string> outKeys)
    {
        var results = new List<TexMaskOverrideSpec>();
        var seenTexSlots = new HashSet<int>();

        for (var i = 0; i < outRgbIdx; i++)
        {
            var sampleM = RegTexSampleStmtRegex.Match(stmts[i].Trim());
            if (!sampleM.Success
                || !int.TryParse(sampleM.Groups["slot"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var texSlot))
            {
                continue;
            }
            var sampleReg = sampleM.Groups["reg"].Value;

            for (var j = i + 1; j < outRgbIdx && j <= i + 12; j++)
            {
                var cur = stmts[j].Trim();
                if (j > i + 1 && AnyTexSampleRegex.IsMatch(cur))
                {
                    break;
                }

                var dotM = IcbDotMaskStmtRegex.Match(cur);
                if (!dotM.Success || !dotM.Groups["src"].Value.Equals(sampleReg, StringComparison.Ordinal))
                {
                    continue;
                }

                var maskReg = dotM.Groups["reg"].Value;
                var maskComp = dotM.Groups["comp"].Value;
                if (j + 1 >= outRgbIdx)
                {
                    break;
                }

                var nextIf = stmts[j + 1].Trim();
                if (!TryParseIfBranches(nextIf, out var ifBranches) || ifBranches.Count != 1 || ifBranches[0].Condition is null)
                {
                    break;
                }

                if (!TryParseSimpleIniParamComparison(
                        ifBranches[0].Condition!,
                        aliasSlots,
                        out var condSlot,
                        out var condComp,
                        out var condOp,
                        out var condVal))
                {
                    break;
                }

                var innerBody = ifBranches[0].Body.Trim();
                if (innerBody.StartsWith('{') && innerBody.EndsWith('}'))
                {
                    innerBody = innerBody[1..^1].Trim();
                }

                var assignM = Regex.Match(
                    innerBody,
                    $@"^{Regex.Escape(maskReg)}\.{Regex.Escape(maskComp)}\s*=\s*(?<srcVar>[A-Za-z_][A-Za-z0-9_]*)\.(?<srcComp>[xyzwrgba])\s*;$");
                if (!assignM.Success)
                {
                    break;
                }

                var srcVar = assignM.Groups["srcVar"].Value;
                var matchesTex = srcVar.Equals(sampleReg, StringComparison.Ordinal)
                    || (texSampleAliases.TryGetValue(srcVar, out var ta) && ta.TexSlot == texSlot);
                if (!matchesTex || !TryParseSwizzleComponentIndex(assignM.Groups["srcComp"].Value[0], out var srcCompIdx))
                {
                    break;
                }

                if (seenTexSlots.Add(texSlot))
                {
                    referencedSlots.Add(condSlot);
                    outKeys.Add($"{CompIndexToChar(condComp)}{condSlot}");
                    results.Add(new TexMaskOverrideSpec(
                        TexSlot: texSlot,
                        CondSlot: condSlot,
                        CondComp: condComp,
                        CondOp: condOp,
                        CondVal: condVal,
                        SrcComp: srcCompIdx));
                }
                break;
            }
        }

        return results;
    }

    private static bool TryResolveWholeIniParamsSlot(
        string expr,
        IReadOnlyDictionary<string, int> aliasSlots,
        out int slot)
    {
        slot = -1;
        var trimmed = expr.Trim();
        if (aliasSlots.TryGetValue(trimmed, out slot))
        {
            return true;
        }

        var m = Regex.Match(
            trimmed,
            @"^IniParams\s*(?:\.\s*Load\s*\(\s*(?:int2\s*\(\s*(?<idx>\d+)\s*,\s*0\s*\)|(?<idx2>\d+))\s*\)|\[\s*(?<idx3>\d+)\s*\])\s*$");
        if (!m.Success)
        {
            return false;
        }

        var slotStr = m.Groups["idx"].Success ? m.Groups["idx"].Value
            : m.Groups["idx2"].Success ? m.Groups["idx2"].Value
            : m.Groups["idx3"].Value;
        return int.TryParse(slotStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out slot);
    }

    private static bool TryParseSimpleIniParamComparison(
        string condExpr,
        IReadOnlyDictionary<string, int> aliasSlots,
        out int condSlot,
        out int condComp,
        out string condOp,
        out double condVal)
    {
        condSlot = -1;
        condComp = 0;
        condOp = string.Empty;
        condVal = 0.0;

        var s = condExpr.Trim();
        while (s.Length >= 2 && s[0] == '(' && FindMatchingParen(s, 0) == s.Length - 1)
        {
            s = s[1..^1].Trim();
        }

        var m = Regex.Match(s, @"^(?<lhs>.+?)\s*(?<op>>=|<=|==|!=|>|<)\s*(?<rhs>.+)$");
        if (!m.Success)
        {
            return false;
        }

        var lhs = m.Groups["lhs"].Value.Trim();
        var op = m.Groups["op"].Value;
        var rhs = m.Groups["rhs"].Value.Trim();

        if (TryResolveIniParamComponent(lhs, aliasSlots, out condSlot, out condComp)
            && TryParseHlslFloatLiteral(rhs, out condVal))
        {
            condOp = op switch
            {
                ">" => "ogt",
                ">=" => "oge",
                "<" => "olt",
                "<=" => "ole",
                "==" => "oeq",
                "!=" => "one",
                _ => string.Empty
            };
            return !string.IsNullOrEmpty(condOp);
        }

        if (TryParseHlslFloatLiteral(lhs, out condVal)
            && TryResolveIniParamComponent(rhs, aliasSlots, out condSlot, out condComp))
        {
            condOp = op switch
            {
                "<" => "ogt",
                "<=" => "oge",
                ">" => "olt",
                ">=" => "ole",
                "==" => "oeq",
                "!=" => "one",
                _ => string.Empty
            };
            return !string.IsNullOrEmpty(condOp);
        }

        return false;
    }

    private static bool TryResolveIniParamComponent(
        string expr,
        IReadOnlyDictionary<string, int> aliasSlots,
        out int slot,
        out int comp)
    {
        slot = -1;
        comp = 0;
        var trimmed = expr.Trim();
        var aliasM = Regex.Match(trimmed, @"^(?<var>[A-Za-z_][A-Za-z0-9_]*)\.(?<c>[xyzwrgba])$");
        if (aliasM.Success
            && aliasSlots.TryGetValue(aliasM.Groups["var"].Value, out slot)
            && TryParseSwizzleComponentIndex(aliasM.Groups["c"].Value[0], out comp))
        {
            return true;
        }

        var directM = Regex.Match(
            trimmed,
            @"^IniParams\s*(?:\.\s*Load\s*\(\s*(?:int2\s*\(\s*(?<idx>\d+)\s*,\s*0\s*\)|(?<idx2>\d+))\s*\)|\[\s*(?<idx3>\d+)\s*\])\s*\.\s*(?<c>[xyzwrgba])$");
        if (!directM.Success || !TryParseSwizzleComponentIndex(directM.Groups["c"].Value[0], out comp))
        {
            return false;
        }

        var slotStr = directM.Groups["idx"].Success ? directM.Groups["idx"].Value
            : directM.Groups["idx2"].Success ? directM.Groups["idx2"].Value
            : directM.Groups["idx3"].Value;
        return int.TryParse(slotStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out slot);
    }

    private static bool TryParseHlslFloatLiteral(string text, out double val)
    {
        var s = text.Trim();
        if (s.EndsWith('f') || s.EndsWith('F'))
        {
            s = s[..^1];
        }
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val);
    }

    private static bool TryParseSwizzleComponentIndex(char c, out int idx)
    {
        idx = c switch
        {
            'x' or 'r' => 0,
            'y' or 'g' => 1,
            'z' or 'b' => 2,
            'w' or 'a' => 3,
            _ => -1
        };
        return idx >= 0;
    }

    private static char CompIndexToChar(int idx) => idx switch
    {
        0 => 'x',
        1 => 'y',
        2 => 'z',
        _ => 'w'
    };

    private static string InvertLlvmFcmpPredicate(string pred) => pred switch
    {
        "ogt" => "ole",
        "oge" => "olt",
        "olt" => "oge",
        "ole" => "ogt",
        "oeq" => "one",
        "one" => "oeq",
        _ => pred
    };

    private static string FormatLlvmFloatLiteral(double v) =>
        ((float)v).ToString("e6", CultureInfo.InvariantCulture);

    private static int FindMatchingParen(string s, int openIdx)
    {
        if (openIdx < 0 || openIdx >= s.Length || s[openIdx] != '(') return -1;
        var depth = 0;
        for (var i = openIdx; i < s.Length; i++)
        {
            if (s[i] == '(') depth++;
            else if (s[i] == ')')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static bool TryMatchFinalOutRgbWrite(
        string stmt,
        string outVar,
        out string? targetReg,
        out bool isPremultiplied)
    {
        targetReg = null;
        isPremultiplied = false;

        // Pattern A: `o0.xyz = r0.xyz * r1.xxx;` or `o0.xyz = r1.xxx * r0.xyz;`
        var premulM = Regex.Match(
            stmt,
            $@"^{Regex.Escape(outVar)}\.(?:xyz|rgb)\s*=\s*(?<a1>[A-Za-z_][A-Za-z0-9_]*)\.(?<s1>[xyzwrgba]{{3}})\s*\*\s*(?<a2>[A-Za-z_][A-Za-z0-9_]*)\.(?<s2>[xyzwrgba]{{1,3}})\s*;$");
        if (premulM.Success)
        {
            var a1 = premulM.Groups["a1"].Value;
            var s1 = premulM.Groups["s1"].Value;
            var a2 = premulM.Groups["a2"].Value;
            var s2 = premulM.Groups["s2"].Value;
            if ((s1 is "xyz" or "rgb") && s2.Distinct().Count() == 1)
            {
                targetReg = a1;
                isPremultiplied = true;
                return true;
            }
            if ((s2 is "xyz" or "rgb") && s1.Distinct().Count() == 1)
            {
                targetReg = a2;
                isPremultiplied = true;
                return true;
            }
        }

        // Pattern B: `o0.xyz = r0.xyz;` or `o0 = r0;`
        var directM = Regex.Match(
            stmt,
            $@"^{Regex.Escape(outVar)}(?:\.(?:xyz|rgb|xyzw|rgba))?\s*=\s*(?<reg>[A-Za-z_][A-Za-z0-9_]*)(?:\.(?:xyz|rgb|xyzw|rgba))?\s*;$");
        if (directM.Success)
        {
            targetReg = directM.Groups["reg"].Value;
            isPremultiplied = false;
            return true;
        }

        return false;
    }

    private static bool TryNormalizePortableRegAssignment(
        string stmt,
        string targetReg,
        IReadOnlyDictionary<string, int> aliasSlots,
        IReadOnlyDictionary<string, (int TexSlot, int SampleStmtIndex, string SampleReg)> texSampleAliases,
        IReadOnlyDictionary<string, string> pureHelpers,
        out string normalized,
        out HashSet<int> slots,
        out HashSet<string> usedAliases,
        out HashSet<string> usedTexAliases)
    {
        normalized = string.Empty;
        slots = [];
        usedAliases = [];
        usedTexAliases = [];

        var m = Regex.Match(stmt, $@"^{Regex.Escape(targetReg)}\.(?<lhsSwiz>xyz|rgb)\s*=\s*(?<rhs>.+);\s*$", RegexOptions.Singleline);
        if (!m.Success)
        {
            return false;
        }

        var rhs = m.Groups["rhs"].Value.Trim();
        if (!IsPortableExpression(rhs, targetReg, aliasSlots, texSampleAliases, pureHelpers, slots, usedAliases, usedTexAliases))
        {
            return false;
        }

        normalized = $"{targetReg}.{m.Groups["lhsSwiz"].Value} = {rhs};";
        return true;
    }

    private static bool TryNormalizePortableIfChain(
        string stmt,
        string targetReg,
        IReadOnlyDictionary<string, int> aliasSlots,
        IReadOnlyDictionary<string, (int TexSlot, int SampleStmtIndex, string SampleReg)> texSampleAliases,
        IReadOnlyDictionary<string, string> pureHelpers,
        out string normalized,
        out HashSet<int> slots,
        out HashSet<string> usedAliases,
        out HashSet<string> usedTexAliases,
        out int guardedUntintedCount)
    {
        normalized = string.Empty;
        slots = [];
        usedAliases = [];
        usedTexAliases = [];
        guardedUntintedCount = 0;

        if (!TryParseIfBranches(stmt, out var branches) || branches.Count == 0)
        {
            return false;
        }

        var branchPairs = new List<(string? Condition, string RhsExpr)>(branches.Count);
        var targetSwiz = "xyz";
        var hasAtLeastOnePureMutation = false;

        for (var i = 0; i < branches.Count; i++)
        {
            var (cond, body) = branches[i];
            if (cond is not null && !IsPortableExpression(cond, targetReg, aliasSlots, texSampleAliases, pureHelpers, slots, usedAliases, usedTexAliases))
            {
                return false;
            }

            var bodyStmts = SplitAndMergeTopLevelStatements(body.Trim().StartsWith('{')
                ? body.Trim()[1..^1]
                : body);
            if (bodyStmts.Count != 1)
            {
                return false;
            }

            if (TryNormalizePortableRegAssignment(
                    bodyStmts[0].Trim(),
                    targetReg,
                    aliasSlots,
                    texSampleAliases,
                    pureHelpers,
                    out var normAssign,
                    out var bSlots,
                    out var bAliases,
                    out var bTexAliases))
            {
                hasAtLeastOnePureMutation = true;
                foreach (var sl in bSlots) slots.Add(sl);
                foreach (var al in bAliases) usedAliases.Add(al);
                foreach (var tal in bTexAliases) usedTexAliases.Add(tal);
                var eqIdx = normAssign.IndexOf('=');
                var lhsPart = normAssign[..eqIdx].Trim();
                var dotIdx = lhsPart.IndexOf('.');
                if (dotIdx >= 0)
                {
                    targetSwiz = lhsPart[(dotIdx + 1)..].Trim();
                }
                var rhsExpr = normAssign[(eqIdx + 1)..].Trim().TrimEnd(';').Trim();
                branchPairs.Add((cond, rhsExpr));
            }
            else if (cond is not null && i + 1 < branches.Count)
            {
                // Guard branch on pure IniParams condition that bypasses recoloring when the expression references non-sliced temporaries:
                // preserve the untinted native output so custom multi-color art remains immune to the tint slider.
                guardedUntintedCount++;
                branchPairs.Add((cond, $"{targetReg}.{targetSwiz}"));
            }
            else
            {
                return false;
            }
        }

        if (!hasAtLeastOnePureMutation)
        {
            return false;
        }

        // Fold `if / else if / else` into a vector-condition HLSL ternary `boolN ? a : b` so DXC Clang
        // lowers every branch directly via `Builder.CreateSelect` (`select i1`) in a single basic block without `br`/`phi`.
        var boolVecType = targetSwiz.Length > 1 ? $"bool{targetSwiz.Length}" : "bool";
        var accExpr = $"{targetReg}.{targetSwiz}";
        var startIdx = branchPairs.Count - 1;
        if (branchPairs[startIdx].Condition is null)
        {
            accExpr = $"({branchPairs[startIdx].RhsExpr})";
            startIdx--;
        }
        for (var i = startIdx; i >= 0; i--)
        {
            var (cond, rhsExpr) = branchPairs[i];
            if (cond is null)
            {
                return false;
            }
            accExpr = targetSwiz.Length > 1
                ? $"((({boolVecType})({cond})) ? ({rhsExpr}) : ({accExpr}))"
                : $"lerp(({accExpr}), ({rhsExpr}), ({cond}) ? 1.0 : 0.0)";
        }

        normalized = $"{targetReg}.{targetSwiz} = {accExpr};";
        return true;
    }

    private static bool IsPortableExpression(
        string expr,
        string targetReg,
        IReadOnlyDictionary<string, int> aliasSlots,
        IReadOnlyDictionary<string, (int TexSlot, int SampleStmtIndex, string SampleReg)> texSampleAliases,
        IReadOnlyDictionary<string, string> pureHelpers,
        HashSet<int> outSlots,
        HashSet<string> outAliases,
        HashSet<string> outTexAliases)
    {
        if (string.IsNullOrWhiteSpace(expr) || ForbiddenEngineSymbolRegex.IsMatch(expr))
        {
            return false;
        }

        foreach (Match sm in IniParamsLoadSlotRegex.Matches(expr))
        {
            var slotStr = sm.Groups["idx"].Success ? sm.Groups["idx"].Value
                : sm.Groups["idx2"].Success ? sm.Groups["idx2"].Value
                : sm.Groups["idx3"].Value;
            if (int.TryParse(slotStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var slot))
            {
                outSlots.Add(slot);
            }
        }

        // Disallow reading `.w` / `.a` of `targetReg` when `targetReg.w` in 3Dmigoto dumps is an unrelated scratch scalar.
        foreach (Match sw in SwizzleAccessRegex.Matches(expr))
        {
            if (sw.Groups["ident"].Value.Equals(targetReg, StringComparison.Ordinal))
            {
                var swiz = sw.Groups["swiz"].Value;
                if (swiz.Contains('w') || swiz.Contains('a'))
                {
                    return false;
                }
            }
        }

        foreach (Match idm in IdentifierTokenRegex.Matches(expr))
        {
            var id = idm.Groups[1].Value;
            if (id.Equals(targetReg, StringComparison.Ordinal)
                || HlslBuiltinKeywords.Contains(id)
                || pureHelpers.ContainsKey(id))
            {
                continue;
            }
            if (aliasSlots.TryGetValue(id, out var aliasSlot))
            {
                outAliases.Add(id);
                outSlots.Add(aliasSlot);
                continue;
            }
            if (texSampleAliases.ContainsKey(id))
            {
                outTexAliases.Add(id);
                continue;
            }
            return false;
        }

        return true;
    }

    private static bool TryParseIfBranches(string stmt, out List<(string? Condition, string Body)> branches)
    {
        branches = [];
        var pos = 0;
        var n = stmt.Length;

        while (pos < n)
        {
            while (pos < n && char.IsWhiteSpace(stmt[pos])) pos++;
            if (pos >= n) break;

            string? cond = null;
            if (MatchKeywordAt(stmt, pos, "if"))
            {
                if (branches.Count > 0) return false;
                pos += 2;
                if (!TryReadParenGroup(stmt, ref pos, out cond)) return false;
            }
            else if (MatchKeywordAt(stmt, pos, "else"))
            {
                if (branches.Count == 0) return false;
                pos += 4;
                while (pos < n && char.IsWhiteSpace(stmt[pos])) pos++;
                if (MatchKeywordAt(stmt, pos, "if"))
                {
                    pos += 2;
                    if (!TryReadParenGroup(stmt, ref pos, out cond)) return false;
                }
            }
            else
            {
                return false;
            }

            while (pos < n && char.IsWhiteSpace(stmt[pos])) pos++;
            if (pos >= n) return false;

            string body;
            if (stmt[pos] == '{')
            {
                var close = FindMatchingBrace(stmt, pos);
                if (close < 0) return false;
                body = stmt[pos..(close + 1)];
                pos = close + 1;
            }
            else
            {
                var semi = FindStatementSemicolon(stmt, pos);
                if (semi < 0) return false;
                body = stmt[pos..(semi + 1)];
                pos = semi + 1;
            }

            branches.Add((cond, body));
        }

        return branches.Count > 0;
    }

    private static bool MatchKeywordAt(string s, int pos, string kw)
    {
        if (pos + kw.Length > s.Length) return false;
        if (!s.AsSpan(pos, kw.Length).SequenceEqual(kw.AsSpan())) return false;
        var after = pos + kw.Length;
        return after == s.Length || !char.IsLetterOrDigit(s[after]) && s[after] != '_';
    }

    private static bool TryReadParenGroup(string s, ref int pos, out string content)
    {
        content = string.Empty;
        while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
        if (pos >= s.Length || s[pos] != '(') return false;
        var depth = 0;
        var start = pos + 1;
        for (var i = pos; i < s.Length; i++)
        {
            if (s[i] == '(') depth++;
            else if (s[i] == ')')
            {
                depth--;
                if (depth == 0)
                {
                    content = s[start..i].Trim();
                    pos = i + 1;
                    return true;
                }
            }
        }
        return false;
    }

    private static int FindStatementSemicolon(string s, int start)
    {
        var paren = 0;
        var brace = 0;
        for (var i = start; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '(') paren++;
            else if (c == ')') paren--;
            else if (c == '{') brace++;
            else if (c == '}') brace--;
            else if (c == ';' && paren == 0 && brace == 0) return i;
        }
        return -1;
    }

    private static List<string> SplitAndMergeTopLevelStatements(string body)
    {
        var raw = new List<string>();
        var start = 0;
        var paren = 0;
        var brace = 0;
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c == '(') paren++;
            else if (c == ')') paren = Math.Max(0, paren - 1);
            else if (c == '{') brace++;
            else if (c == '}')
            {
                brace = Math.Max(0, brace - 1);
                if (brace == 0 && paren == 0)
                {
                    var seg = body[start..(i + 1)].Trim();
                    if (!string.IsNullOrEmpty(seg)) raw.Add(seg);
                    start = i + 1;
                }
            }
            else if (c == ';' && brace == 0 && paren == 0)
            {
                var seg = body[start..(i + 1)].Trim();
                if (!string.IsNullOrEmpty(seg)) raw.Add(seg);
                start = i + 1;
            }
        }

        var merged = new List<string>(raw.Count);
        foreach (var s in raw)
        {
            if (merged.Count > 0 && MatchKeywordAt(s, 0, "else"))
            {
                merged[^1] = merged[^1] + " " + s;
            }
            else
            {
                merged.Add(s);
            }
        }
        return merged;
    }

    private static int FindMatchingBrace(string s, int openBraceIdx)
    {
        if (openBraceIdx < 0 || openBraceIdx >= s.Length || s[openBraceIdx] != '{')
        {
            return -1;
        }
        var depth = 0;
        for (var i = openBraceIdx; i < s.Length; i++)
        {
            if (s[i] == '{') depth++;
            else if (s[i] == '}')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static string StripComments(string text)
    {
        var noBlock = Regex.Replace(text, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        return Regex.Replace(noBlock, @"//[^\r\n]*", string.Empty);
    }
}
