using System.Text.RegularExpressions;

namespace ProjectBunny.Core.Services.Converter;

internal static class HlslDx12Shim
{
    public static bool Is2dUiOverlayShader(string sectionName, string body)
    {
        if (sectionName.Equals("CustomShaderElement", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (Regex.IsMatch(body, @"draw_2d\.hlsl", RegexOptions.IgnoreCase))
        {
            return true;
        }
        return Regex.IsMatch(body, @"o0\s*=\s*set_viewport(?:\s+no_view_cache)?\s+bb\b", RegexOptions.IgnoreCase)
            && Regex.IsMatch(body, @"topology\s*=\s*(?:triangle_(?:strip|list)|point_list)\b", RegexOptions.IgnoreCase);
    }

    public static bool TryClassifyShapeKeyShader(ModSourceVfs vfs, string baseDir, string sectionName, string body, out bool isAnim)
    {
        isAnim = false;
        var csMatch = Regex.Match(body, @"^[ \t]*cs[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (!csMatch.Success) return false;
        var csRel = csMatch.Groups[1].Value.Trim();
        var fileName = Path.GetFileName(csRel.Replace('\\', '/'));

        var hlslPath = vfs.ResolvePath(baseDir, csRel);
        string? hlslText = null;
        if (hlslPath is not null)
        {
            try { hlslText = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(hlslPath)); } catch { }
        }

        var looksLikeAnimFile = fileName.Equals("anim.hlsl", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("animation.hlsl", StringComparison.OrdinalIgnoreCase);
        var looksLikeShapeFile = fileName.Equals("Shapes.hlsl", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("ShapeKeys.hlsl", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("ShapeKey.hlsl", StringComparison.OrdinalIgnoreCase);

        if (hlslText is not null)
        {
            var hasShapeFormula = hlslText.Contains("rw_buffer", StringComparison.OrdinalIgnoreCase)
                && hlslText.Contains("shapekey", StringComparison.OrdinalIgnoreCase)
                && hlslText.Contains("IniParams", StringComparison.OrdinalIgnoreCase);
            if (hasShapeFormula)
            {
                isAnim = hlslText.Contains("sin(", StringComparison.OrdinalIgnoreCase);
                return true;
            }
        }

        if (looksLikeAnimFile)
        {
            isAnim = true;
            return true;
        }
        if (looksLikeShapeFile)
        {
            isAnim = false;
            return true;
        }

        return false;
    }

    public static bool TryClassifyCustomLbsSkinningShader(
        ModSourceVfs vfs,
        string baseDir,
        string sectionName,
        string body)
    {
        var csMatch = Regex.Match(body, @"^[ \t]*cs[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (!csMatch.Success) return false;
        var csRel = csMatch.Groups[1].Value.Trim();
        var hlslPath = vfs.ResolvePath(baseDir, csRel);
        if (hlslPath is null || !vfs.HasBytes(hlslPath)) return false;

        string hlslText;
        try
        {
            hlslText = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(hlslPath));
        }
        catch
        {
            return false;
        }

        if (Regex.IsMatch(hlslText, @"\bRWTexture2D(?:Array)?\b")
            || hlslText.Contains("shapekey", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var hasBoneBuffer = Regex.IsMatch(hlslText, @"\bBuffer\s*<\s*float4\s*>[^;]*:\s*register\s*\(\s*t0\s*\)", RegexOptions.IgnoreCase);
        var hasBasePos = Regex.IsMatch(hlslText, @"\bStructuredBuffer\s*<[^>]+>[^;]*:\s*register\s*\(\s*t1\s*\)", RegexOptions.IgnoreCase);
        var hasBlend = Regex.IsMatch(hlslText, @"\bStructuredBuffer\s*<[^>]+>[^;]*:\s*register\s*\(\s*t2\s*\)", RegexOptions.IgnoreCase);
        var hasOutPos = Regex.IsMatch(hlslText, @"\bRWStructuredBuffer\s*<[^>]+>[^;]*:\s*register\s*\(\s*u0\s*\)", RegexOptions.IgnoreCase);
        var hasLbsMath = hlslText.Contains("SV_DispatchThreadID", StringComparison.OrdinalIgnoreCase)
            && hlslText.Contains("dot(", StringComparison.OrdinalIgnoreCase)
            && hlslText.Contains(".Load(", StringComparison.OrdinalIgnoreCase);

        return hasBoneBuffer && hasBasePos && hasBlend && hasOutPos && hasLbsMath;
    }

    public static bool TryClassifyTextureComputeShader(
        ModSourceVfs vfs,
        string iniPath,
        string baseDir,
        string sectionName,
        string body,
        out TextureComputeShaderInfo? info)
    {
        info = null;
        var csMatch = Regex.Match(body, @"^[ \t]*cs[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (!csMatch.Success) return false;
        var csRel = csMatch.Groups[1].Value.Trim();
        var hlslPath = vfs.ResolvePath(baseDir, csRel);
        if (hlslPath is null || !vfs.HasBytes(hlslPath)) return false;

        string hlslText;
        try
        {
            hlslText = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(hlslPath));
        }
        catch
        {
            return false;
        }

        if (!Regex.IsMatch(hlslText, @"\bRWTexture2D(?:Array)?\b"))
        {
            return false;
        }

        info = new TextureComputeShaderInfo(iniPath, baseDir, sectionName, body, csRel, hlslPath);
        return true;
    }

    public static bool HasMissingShaderFile(ModSourceVfs vfs, string baseDir, string body)
    {
        var anyShaderBind = false;
        foreach (Match m in Dx11IniSyntax.HlslShaderBindRegex.Matches(body))
        {
            var rel = m.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(rel) || rel.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            anyShaderBind = true;
            var resolved = vfs.ResolvePath(baseDir, rel);
            if (resolved is null || !vfs.HasBytes(resolved))
            {
                return true;
            }
        }
        return anyShaderBind && false;
    }

    public static bool TryClassifyBonePaletteModifierShader(
        ModSourceVfs vfs,
        IReadOnlyList<ParsedIniDoc> docs,
        string baseDir,
        string sectionName,
        string body)
    {
        if (Regex.IsMatch(body, @"^[ \t]*(?:vs|ps)[ \t]*=[ \t]*(?!null\b)\S+", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            return false;
        }
        var csMatch = Regex.Match(body, @"^[ \t]*cs[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (!csMatch.Success) return false;
        var csRel = csMatch.Groups[1].Value.Trim();
        var hlslPath = vfs.ResolvePath(baseDir, csRel);
        if (hlslPath is null || !vfs.HasBytes(hlslPath)) return false;

        string hlslText;
        try
        {
            hlslText = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(hlslPath));
        }
        catch
        {
            return false;
        }

        if (Regex.IsMatch(hlslText, @"\bRWTexture2D(?:Array)?\b")
            || hlslText.Contains("shapekey", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Pattern A: INI caller or shader intercepts DX11 VS bone-palette SRV `vs-t0` (`ResourceOrig = ref/copy vs-t0` + `vs-t0 = ref ResourceOut`).
        static bool TouchesVsBonePaletteSlot(string text) =>
            Regex.IsMatch(text, @"=\s*(?:ref|copy)\s+vs-t0\b|^[ \t]*(?:pre[ \t]+|post[ \t]+)?vs-t0\s*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);

        if (TouchesVsBonePaletteSlot(body))
        {
            return true;
        }

        var escapedName = Regex.Escape(sectionName);
        foreach (var doc in docs)
        {
            foreach (var (sName, sBody) in doc.Sections)
            {
                if (!sName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                    && !sName.StartsWith("TextureOverride", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (Regex.IsMatch(sBody, $@"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*{escapedName}\b", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                    && TouchesVsBonePaletteSlot(sBody))
                {
                    return true;
                }
            }
        }

        // Pattern B: HLSL transforms a 3x4 BoneMat palette StructuredBuffer (t0 -> u0) with spring state (u1) without vertex-stream skinning.
        var hasBoneMatStruct = Regex.IsMatch(hlslText, @"\bstruct\s+BoneMat\b")
            && Regex.IsMatch(hlslText, @"\bStructuredBuffer\s*<\s*BoneMat\s*>\s+\w+\s*:\s*register\s*\(\s*t0\s*\)")
            && Regex.IsMatch(hlslText, @"\bRWStructuredBuffer\s*<\s*BoneMat\s*>\s+\w+\s*:\s*register\s*\(\s*u0\s*\)");
        return hasBoneMatStruct;
    }

    public static string NormalizeHlslForDx12Dxc(string hlslText, bool isComputeShader = false)
    {
        if (isComputeShader)
        {
            // Eliminate SamplerState bindings in 2D compute shaders completely (Unity's compute root signature declares an unbound sampler table,
            // which would otherwise fail inherited sampler resolution) by replacing SampleLevel/Sample with an exact Load-based bilinear clamp helper.
            var samplerNames = new HashSet<string>(StringComparer.Ordinal);
            var withoutSamplers = Regex.Replace(
                hlslText,
                @"\bSampler(?:Comparison)?State\s+([A-Za-z_][A-Za-z0-9_]*)\s*(?::\s*register\s*\([^)]*\))?\s*(?:\{[^}]*\})?\s*;",
                m =>
                {
                    samplerNames.Add(m.Groups[1].Value);
                    return string.Empty;
                },
                RegexOptions.Singleline);

            if (samplerNames.Count > 0 || Regex.IsMatch(withoutSamplers, @"\.\s*Sample(?:Level)?\s*\("))
            {
                withoutSamplers = Regex.Replace(
                    withoutSamplers,
                    @"\b([A-Za-z_][A-Za-z0-9_]*)\s*\.\s*SampleLevel\s*\(\s*[A-Za-z_][A-Za-z0-9_]*\s*,\s*([^,]+?)\s*,\s*[^)]+?\)",
                    "PB_SampleLinearClamp($1, $2)");
                withoutSamplers = Regex.Replace(
                    withoutSamplers,
                    @"\b([A-Za-z_][A-Za-z0-9_]*)\s*\.\s*Sample\s*\(\s*[A-Za-z_][A-Za-z0-9_]*\s*,\s*([^)]+?)\)",
                    "PB_SampleLinearClamp($1, $2)");

                const string helper = """
                float4 PB_SampleLinearClamp(Texture2D<float4> tex, float2 uv)
                {
                    uint w = 0, h = 0;
                    tex.GetDimensions(w, h);
                    if (w == 0 || h == 0) return float4(0, 0, 0, 0);
                    float2 coord = saturate(uv) * float2(w, h) - 0.5f;
                    float2 baseC = floor(coord);
                    float2 f = coord - baseC;
                    int2 maxP = int2(int(w) - 1, int(h) - 1);
                    int2 p0 = clamp(int2(baseC), int2(0, 0), maxP);
                    int2 p1 = clamp(p0 + int2(1, 1), int2(0, 0), maxP);
                    float4 c00 = tex.Load(int3(p0.x, p0.y, 0));
                    float4 c10 = tex.Load(int3(p1.x, p0.y, 0));
                    float4 c01 = tex.Load(int3(p0.x, p1.y, 0));
                    float4 c11 = tex.Load(int3(p1.x, p1.y, 0));
                    return lerp(lerp(c00, c10, f.x), lerp(c01, c11, f.x), f.y);
                }

                """;
                return helper + withoutSamplers;
            }
            return withoutSamplers;
        }

        var nextSamplerReg = 0;
        return Regex.Replace(
            hlslText,
            @"\b(Sampler(?:Comparison)?State\s+[A-Za-z_][A-Za-z0-9_]*)\s*(?::\s*register\s*\(\s*s(\d+)\s*\))?\s*\{[^}]*\}\s*;",
            m =>
            {
                var reg = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : nextSamplerReg++;
                if (m.Groups[2].Success && reg >= nextSamplerReg) nextSamplerReg = reg + 1;
                return $"{m.Groups[1].Value} : register(s{reg});";
            },
            RegexOptions.Singleline);
    }

    public static Dictionary<string, ShapeKeyPipeline> BuildShapeKeyPipelines(
        List<ParsedIniDoc> docs,
        Dictionary<string, (string IniPath, string BaseDir, string Name, string Body, bool IsAnim)> shapeShaders,
        out HashSet<string> consumedShaders)
    {
        var pipelines = new Dictionary<string, ShapeKeyPipeline>(StringComparer.OrdinalIgnoreCase);
        consumedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (shapeShaders.Count == 0) return pipelines;

        // Collect IniParams (x100/y100/z100/w100, x88, etc.) assigned in caller CommandLists right before `run = <ShapeShader>`.
        var callerParamsByShader = new Dictionary<string, List<(string Comp, int Reg, string Expr)>>(StringComparer.OrdinalIgnoreCase);
        var callerCmdsByShader = new Dictionary<string, List<(string CmdName, List<string> AllRunTargets)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in docs)
        {
            foreach (var (sName, sBody) in doc.Sections)
            {
                if (!sName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)) continue;
                var pendingParams = new List<(string Comp, int Reg, string Expr)>();
                var allRuns = new List<string>();
                var matchedShadersInCmd = new List<string>();

                foreach (var rawLine in sBody.Split(['\r', '\n']))
                {
                    var line = rawLine.Split(';')[0].Trim();
                    if (string.IsNullOrEmpty(line)) continue;

                    var pM = Regex.Match(line, @"^([xyzw])(\d+)\s*=\s*(.+)$", RegexOptions.IgnoreCase);
                    if (pM.Success)
                    {
                        pendingParams.Add((pM.Groups[1].Value.ToLowerInvariant(), int.Parse(pM.Groups[2].Value), pM.Groups[3].Value.Trim()));
                        continue;
                    }

                    var rM = Regex.Match(line, @"^(?:pre[ \t]+|post[ \t]+)?run\s*=\s*([^\s;]+)", RegexOptions.IgnoreCase);
                    if (rM.Success)
                    {
                        var target = rM.Groups[1].Value.Trim();
                        allRuns.Add(target);
                        if (shapeShaders.ContainsKey(target))
                        {
                            matchedShadersInCmd.Add(target);
                            if (pendingParams.Count > 0)
                            {
                                callerParamsByShader[target] = pendingParams.ToList();
                            }
                        }
                    }
                }

                foreach (var sh in matchedShadersInCmd)
                {
                    if (!callerCmdsByShader.TryGetValue(sh, out var list))
                    {
                        list = [];
                        callerCmdsByShader[sh] = list;
                    }
                    list.Add((sName, allRuns));
                }
            }
        }

        foreach (var (_, _, name, body, _) in shapeShaders.Values.Where(s => !s.IsAnim))
        {
            string? targetPos = null;
            string? basePos = null;
            string? curParam = null;
            string? curShape = null;
            var inlineParams = new List<(string Comp, int Reg, string Expr)>();
            var multiShapeSlots = new SortedDictionary<int, string>();
            var steps = new List<ShapeKeyStep>();
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
            var condStack = new Stack<string>();

            foreach (var rawLine in body.Split(['\r', '\n']))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith(';')) continue;

                var ifM = Regex.Match(line, @"^if\s+(.+)$", RegexOptions.IgnoreCase);
                if (ifM.Success)
                {
                    condStack.Push(ifM.Groups[1].Value.Trim());
                    continue;
                }
                if (Regex.IsMatch(line, @"^endif\b", RegexOptions.IgnoreCase))
                {
                    if (condStack.Count > 0) condStack.Pop();
                    continue;
                }

                var pM = Regex.Match(line, @"^([xyzw])(\d+)\s*=\s*(.+)$", RegexOptions.IgnoreCase);
                if (pM.Success)
                {
                    var comp = pM.Groups[1].Value.ToLowerInvariant();
                    var reg = int.Parse(pM.Groups[2].Value);
                    var expr = pM.Groups[3].Value.Trim();
                    inlineParams.Add((comp, reg, expr));
                    if (comp == "x") curParam = expr;
                    continue;
                }

                var t50M = Regex.Match(line, @"^cs-t50\s*=\s*(?:copy\s+|ref\s+)?(Resource[^\s;]+)", RegexOptions.IgnoreCase);
                if (t50M.Success)
                {
                    basePos ??= t50M.Groups[1].Value.Trim();
                    continue;
                }

                var tShapeM = Regex.Match(line, @"^cs-t(5[1-9]|[6-9]\d)\s*=\s*(?:copy\s+|ref\s+)?(Resource[^\s;]+)", RegexOptions.IgnoreCase);
                if (tShapeM.Success)
                {
                    var slot = int.Parse(tShapeM.Groups[1].Value);
                    var res = tShapeM.Groups[2].Value.Trim();
                    multiShapeSlots[slot] = res;
                    if (slot == 51) curShape = res;
                    continue;
                }

                var u5M = Regex.Match(line, @"^cs-u5\s*=\s*(?:copy\s+|ref\s+)?(Resource[^\s;]+)", RegexOptions.IgnoreCase);
                if (u5M.Success)
                {
                    basePos ??= u5M.Groups[1].Value.Trim();
                    continue;
                }

                var refTargetM = Regex.Match(line, @"^(Resource[^\s=]+)\s*=\s*ref\s+cs-u\d+", RegexOptions.IgnoreCase);
                if (refTargetM.Success)
                {
                    targetPos ??= refTargetM.Groups[1].Value.Trim();
                    continue;
                }

                if (Regex.IsMatch(line, @"^Dispatch\s*=", RegexOptions.IgnoreCase))
                {
                    var cond = condStack.Count > 0 ? string.Join(" && ", condStack.Reverse()) : null;
                    if (multiShapeSlots.Count > 1)
                    {
                        var effectiveParams = new List<(string Comp, int Reg, string Expr)>();
                        if (callerParamsByShader.TryGetValue(name, out var cParams)) effectiveParams.AddRange(cParams);
                        effectiveParams.AddRange(inlineParams);

                        var compOrder = new[] { "x", "y", "z", "w" };
                        var distinctRegs = new List<int>();
                        foreach (var p in effectiveParams)
                        {
                            if (!distinctRegs.Contains(p.Reg))
                            {
                                distinctRegs.Add(p.Reg);
                            }
                        }

                        var slotIdx = 0;
                        foreach (var (slot, sRes) in multiShapeSlots)
                        {
                            var relSlot = slot - 51;
                            var regGroup = relSlot >= 0 ? relSlot / 4 : -1;
                            var expectedComp = relSlot >= 0 ? compOrder[relSlot % 4] : null;
                            (string Comp, int Reg, string Expr) matched = default;
                            if (expectedComp is not null && regGroup >= 0 && regGroup < distinctRegs.Count)
                            {
                                var targetReg = distinctRegs[regGroup];
                                matched = effectiveParams.LastOrDefault(p => p.Reg == targetReg && p.Comp == expectedComp);
                            }
                            if (string.IsNullOrWhiteSpace(matched.Expr) && distinctRegs.Count <= 1 && expectedComp is not null && relSlot < 4)
                            {
                                matched = effectiveParams.LastOrDefault(p => p.Comp == expectedComp);
                            }
                            var paramExpr = !string.IsNullOrWhiteSpace(matched.Expr)
                                ? matched.Expr
                                : (slotIdx < effectiveParams.Count ? effectiveParams[slotIdx].Expr : null);
                            if (!string.IsNullOrWhiteSpace(paramExpr))
                            {
                                steps.Add(new ShapeKeyStep(false, paramExpr, sRes, cond, []));
                            }
                            slotIdx++;
                        }
                        multiShapeSlots.Clear();
                    }
                    else
                    {
                        var effParam = curParam;
                        if (string.IsNullOrWhiteSpace(effParam) && callerParamsByShader.TryGetValue(name, out var cParams) && cParams.Count > 0)
                        {
                            effParam = cParams[^1].Expr;
                        }
                        if (!string.IsNullOrWhiteSpace(effParam) && !string.IsNullOrWhiteSpace(curShape))
                        {
                            steps.Add(new ShapeKeyStep(false, effParam, curShape, cond, []));
                        }
                        multiShapeSlots.Clear();
                    }
                    continue;
                }

                var runM = Regex.Match(line, @"^run\s*=\s*([^\s;]+)", RegexOptions.IgnoreCase);
                if (runM.Success && shapeShaders.TryGetValue(runM.Groups[1].Value.Trim(), out var child))
                {
                    usedNames.Add(child.Name);
                    string? childParam = null;
                    string? childShape = null;
                    var childPreStmts = new List<string>();
                    foreach (var cRaw in child.Body.Split(['\r', '\n']))
                    {
                        var cl = cRaw.Trim();
                        if (string.IsNullOrEmpty(cl) || cl.StartsWith(';')) continue;
                        var cxM = Regex.Match(cl, @"^x\d+\s*=\s*(.+)$", RegexOptions.IgnoreCase);
                        if (cxM.Success) { childParam = cxM.Groups[1].Value.Trim(); continue; }
                        var ct51M = Regex.Match(cl, @"^cs-t51\s*=\s*(?:copy\s+|ref\s+)?(Resource[^\s;]+)", RegexOptions.IgnoreCase);
                        if (ct51M.Success) { childShape = ct51M.Groups[1].Value.Trim(); continue; }
                        var ct50M = Regex.Match(cl, @"^cs-t50\s*=\s*(?:copy\s+|ref\s+)?(Resource[^\s;]+)", RegexOptions.IgnoreCase);
                        if (ct50M.Success) { basePos ??= ct50M.Groups[1].Value.Trim(); continue; }
                        if (cl.StartsWith('$') && cl.Contains('='))
                        {
                            childPreStmts.Add(cl);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(childParam) && !string.IsNullOrWhiteSpace(childShape))
                    {
                        var cond = condStack.Count > 0 ? string.Join(" && ", condStack.Reverse()) : null;
                        steps.Add(new ShapeKeyStep(child.IsAnim, childParam, childShape, cond, childPreStmts));
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(targetPos) && !string.IsNullOrWhiteSpace(basePos) && steps.Count > 0)
            {
                pipelines[targetPos] = new ShapeKeyPipeline(targetPos, basePos, steps, usedNames);
                foreach (var u in usedNames) consumedShaders.Add(u);
                if (callerCmdsByShader.TryGetValue(name, out var callers))
                {
                    foreach (var (cmdName, allRuns) in callers)
                    {
                        if (allRuns.Count > 0 && allRuns.All(r => usedNames.Contains(r)))
                        {
                            consumedShaders.Add(cmdName);
                        }
                    }
                }
            }
        }

        return pipelines;
    }

    public static Dictionary<string, LiveMorphRetargetPipeline> BuildLiveMorphRetargetPipelines(
        ModSourceVfs vfs,
        List<ParsedIniDoc> docs,
        Dictionary<string, (string IniPath, string BaseDir, string Name, string Body)> customComputeShaders,
        Dictionary<(string Ini, string Name), Dictionary<string, string>> resourcesByKey,
        out HashSet<string> consumedShaders)
    {
        var pipelines = new Dictionary<string, LiveMorphRetargetPipeline>(StringComparer.OrdinalIgnoreCase);
        consumedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (customComputeShaders.Count < 2) return pipelines;

        static (string? CsRel, List<(int Slot, string Res)> Srvs, List<(int Slot, string Res)> Uavs, (int X, int Y, int Z)? Dispatch) ParseComputeSectionBeforeDispatch(string body)
        {
            string? csRel = null;
            var srvs = new List<(int Slot, string Res)>();
            var uavs = new List<(int Slot, string Res)>();
            (int X, int Y, int Z)? disp = null;

            foreach (var rawLine in body.Split(['\r', '\n']))
            {
                var line = rawLine.Split(';')[0].Trim();
                if (string.IsNullOrEmpty(line)) continue;

                var csM = Regex.Match(line, @"^cs\s*=\s*([^\s;]+)$", RegexOptions.IgnoreCase);
                if (csM.Success)
                {
                    csRel = csM.Groups[1].Value.Trim();
                    continue;
                }

                var dispM = Regex.Match(line, @"^dispatch\s*=\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)", RegexOptions.IgnoreCase);
                if (dispM.Success)
                {
                    disp = (int.Parse(dispM.Groups[1].Value), int.Parse(dispM.Groups[2].Value), int.Parse(dispM.Groups[3].Value));
                    break;
                }

                var srvM = Regex.Match(line, @"^cs-t(\d+)\s*=\s*(?:ref\s+|copy\s+)?(Resource[^\s;]+)$", RegexOptions.IgnoreCase);
                if (srvM.Success)
                {
                    srvs.Add((int.Parse(srvM.Groups[1].Value), srvM.Groups[2].Value.Trim()));
                    continue;
                }

                var uavM = Regex.Match(line, @"^cs-u(\d+)\s*=\s*(?:ref\s+|copy\s+)?(Resource[^\s;]+)$", RegexOptions.IgnoreCase);
                if (uavM.Success)
                {
                    uavs.Add((int.Parse(uavM.Groups[1].Value), uavM.Groups[2].Value.Trim()));
                }
            }

            return (csRel, srvs, uavs, disp);
        }

        foreach (var doc in docs)
        {
            foreach (var (sName, sBody) in doc.Sections)
            {
                if (!sName.StartsWith("TextureOverride", StringComparison.OrdinalIgnoreCase)) continue;
                var copyM = Regex.Match(sBody, @"^[ \t]*(Resource[^\s=;]+)[ \t]*=[ \t]*copy[ \t]+vb0\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (!copyM.Success) continue;

                var targetCurrentRes = copyM.Groups[1].Value.Trim();
                var afterCopy = sBody[copyM.Index..];
                var runMatches = Regex.Matches(afterCopy, @"^[ \t]*run[ \t]*=[ \t]*(CustomShader[^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (runMatches.Count < 2) continue;

                var recoverSecName = runMatches[0].Groups[1].Value.Trim();
                var applySecName = runMatches[1].Groups[1].Value.Trim();
                if (!customComputeShaders.TryGetValue(recoverSecName, out var recoverSec)
                    || !customComputeShaders.TryGetValue(applySecName, out var applySec))
                {
                    continue;
                }

                var rec = ParseComputeSectionBeforeDispatch(recoverSec.Body);
                var app = ParseComputeSectionBeforeDispatch(applySec.Body);
                if (string.IsNullOrEmpty(rec.CsRel) || rec.Dispatch is null || rec.Uavs.Count != 1
                    || string.IsNullOrEmpty(app.CsRel) || app.Dispatch is null || app.Uavs.Count != 1)
                {
                    continue;
                }

                var recHlslVfs = vfs.ResolvePath(recoverSec.BaseDir, rec.CsRel);
                var appHlslVfs = vfs.ResolvePath(applySec.BaseDir, app.CsRel);
                if (recHlslVfs is null || appHlslVfs is null) continue;

                var targetSrvIdx = rec.Srvs.FindIndex(x => x.Res.Equals(targetCurrentRes, StringComparison.OrdinalIgnoreCase));
                if (targetSrvIdx < 0) continue;
                var targetSlot = rec.Srvs[targetSrvIdx].Slot;
                var recExtraSrvs = rec.Srvs.Where((_, idx) => idx != targetSrvIdx).ToList();
                if (recExtraSrvs.Count == 0 || recExtraSrvs.Any(x => x.Slot == 0)) continue;

                var weightsRes = rec.Uavs[0].Res;
                var weightsUavSlot = rec.Uavs[0].Slot;

                var appWeightsIdx = app.Srvs.FindIndex(x => x.Res.Equals(weightsRes, StringComparison.OrdinalIgnoreCase));
                if (appWeightsIdx < 0) continue;
                var appWeightsSlot = app.Srvs[appWeightsIdx].Slot;
                var morphedOutRes = app.Uavs[0].Res;
                var morphedUavSlot = app.Uavs[0].Slot;

                var appRemainingSrvs = app.Srvs.Where((_, idx) => idx != appWeightsIdx).ToList();
                if (appRemainingSrvs.Count == 0) continue;

                // Identify BasisPosResource among Apply's remaining SRVs (smallest file-backed buffer or matching morphedOutRes initial filename).
                string? morphedInitFile = resourcesByKey.TryGetValue((doc.RelativePosixPath, morphedOutRes.ToLowerInvariant()), out var mKv)
                    && mKv.TryGetValue("filename", out var mf) ? mf : null;

                (int Slot, string Res)? chosenBasis = null;
                var bestBasisBytes = long.MaxValue;
                foreach (var cand in appRemainingSrvs)
                {
                    if (!resourcesByKey.TryGetValue((applySec.IniPath, cand.Res.ToLowerInvariant()), out var cKv)
                        || !cKv.TryGetValue("filename", out var cFile))
                    {
                        continue;
                    }
                    var cVfs = vfs.ResolvePath(applySec.BaseDir, cFile);
                    if (cVfs is null) continue;
                    if (!string.IsNullOrEmpty(morphedInitFile) && cFile.Equals(morphedInitFile, StringComparison.OrdinalIgnoreCase))
                    {
                        chosenBasis = cand;
                        break;
                    }
                    var len = vfs.GetEntryLength(cVfs);
                    if (len > 0 && len < bestBasisBytes)
                    {
                        bestBasisBytes = len;
                        chosenBasis = cand;
                    }
                }

                if (chosenBasis is null) continue;
                var appExtraSrvs = appRemainingSrvs
                    .Where(x => !x.Res.Equals(chosenBasis.Value.Res, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                pipelines[morphedOutRes] = new LiveMorphRetargetPipeline(
                    OutputMorphedResource: morphedOutRes,
                    BasisPosResource: chosenBasis.Value.Res,
                    TargetCurrentResource: targetCurrentRes,
                    WeightsResource: weightsRes,
                    RecoverSectionName: recoverSecName,
                    RecoverHlslVfsPath: recHlslVfs,
                    RecoverTargetSlot: targetSlot,
                    RecoverExtraSrvs: recExtraSrvs,
                    RecoverWeightsUavSlot: weightsUavSlot,
                    RecoverDispatch: rec.Dispatch.Value,
                    ApplySectionName: applySecName,
                    ApplyHlslVfsPath: appHlslVfs,
                    ApplyBasisSlot: chosenBasis.Value.Slot,
                    ApplyExtraSrvs: appExtraSrvs,
                    ApplyWeightsSrvSlot: appWeightsSlot,
                    ApplyResultUavSlot: morphedUavSlot,
                    ApplyDispatch: app.Dispatch.Value);

                consumedShaders.Add(recoverSecName);
                consumedShaders.Add(applySecName);
            }
        }

        return pipelines;
    }

    public static string RewriteRecoverHlslForNativeCsT0(
        string hlslText,
        int oldTargetSlot,
        Dictionary<(string Kind, int Slot), (int Elements, int Stride)> slotDimensions)
    {
        var rewritten = Regex.Replace(
            hlslText,
            $@":\s*register\s*\(\s*t{oldTargetSlot}\s*\)",
            ": register(t0)",
            RegexOptions.IgnoreCase);

        var varDims = new Dictionary<string, (int Elements, int Stride)>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(rewritten, @"\b([A-Za-z_][A-Za-z0-9_]*)\s*:\s*register\s*\(\s*([tuTU])(\d+)\s*\)"))
        {
            var varName = m.Groups[1].Value;
            var kind = m.Groups[2].Value.ToLowerInvariant();
            var slot = int.Parse(m.Groups[3].Value);
            if (slotDimensions.TryGetValue((kind, slot), out var dim))
            {
                varDims[varName] = dim;
            }
        }

        foreach (var (varName, (elems, stride)) in varDims)
        {
            rewritten = Regex.Replace(
                rewritten,
                $@"\b{Regex.Escape(varName)}\s*\.\s*GetDimensions\s*\(\s*([A-Za-z_][A-Za-z0-9_]*)\s*,\s*([A-Za-z_][A-Za-z0-9_]*)\s*\)\s*;",
                m => $"{{ {m.Groups[1].Value} = {elems}u; {m.Groups[2].Value} = {stride}u; }}");
            rewritten = Regex.Replace(
                rewritten,
                $@"\b{Regex.Escape(varName)}\s*\.\s*GetDimensions\s*\(\s*([A-Za-z_][A-Za-z0-9_]*)\s*\)\s*;",
                m => $"{{ {m.Groups[1].Value} = {(long)elems * stride}u; }}");
        }

        return rewritten;
    }
}
