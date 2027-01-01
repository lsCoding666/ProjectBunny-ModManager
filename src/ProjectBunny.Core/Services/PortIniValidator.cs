using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

/// <summary>
/// Post-generation and diagnostic static compiler linter for Project Bunny DX12 v3 INI packages.
/// Catches dangling Resource/CommandList/CustomShader references, compute dispatches inside 3D RenderPasses,
/// undeclared/case-mismatched $variables, orphan handling=skip draws, and invalid DX12 HLSL constructs.
/// </summary>
public static class PortIniValidator
{
    private static readonly Regex SectionRegex = new(
        @"^\[[ \t]*([^\]\r\n]+)[ \t]*\][ \t]*\r?\n(.*?)(?=^\[|\z)",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex GlobalVarRegex = new(
        @"^[ \t]*global(?:\s+persist)?(?:\s+export)?\s+(\$[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LocalVarRegex = new(
        @"^[ \t]*local\s+(\$[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VarTokenRegex = new(
        @"\$[A-Za-z_][A-Za-z0-9_]*",
        RegexOptions.Compiled);

    private static readonly Regex UnresolvedCrossNsVarRegex = new(
        @"\$\\[A-Za-z0-9_.\-\\]+",
        RegexOptions.Compiled);

    private static readonly Regex ResourceAssignRegex = new(
        @"^[ \t]*(?:pre\s+|post\s+)?(?:this|vb\d+|ib|(?:ps|vs|cs|gs|hs|ds)-t\d+|(?:ps|cs)-u\d+|cs_preskin_output_resource)\s*=\s*(?:ref\s+|copy\s+|unless_null\s+)*([^\s;\r\n]+)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PaletteResRegex = new(
        @"^[ \t]*cs_preskin_palette_resource\s*=\s*([^\s;\r\n]+)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RunTargetRegex = new(
        @"^[ \t]*(?:pre\s+|post\s+)?(?:run|cs_preskin_command_list)\s*=\s*([^;\r\n]+)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DrawCallRegex = new(
        @"^[ \t]*(?:drawindexed|draw|drawindexedinstanced|drawinstanced)\s*=",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HlslRefRegex = new(
        @"^[ \t]*(cs|vs|ps|gs|hs|ds)\s*=\s*([^\r\n;]+)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IReadOnlyList<DiagnosticFinding> Validate(
        string entryIniPath,
        bool strictVariables = false)
    {
        var findings = new List<DiagnosticFinding>();
        if (!File.Exists(entryIniPath))
        {
            return findings;
        }

        var allDocs = LoadIniTree(Path.GetFullPath(entryIniPath));
        var allSections = new List<(string Name, string Body, string FileDir)>();
        var definedSections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (filePath, text) in allDocs)
        {
            var dir = Path.GetDirectoryName(filePath) ?? string.Empty;
            var headerSliceEnd = text.IndexOf('[');
            var headerText = headerSliceEnd >= 0 ? text[..headerSliceEnd] : text;
            var nsMatch = Regex.Match(headerText, @"^[ \t]*namespace[ \t]*=[ \t]*([^\s;\r\n]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            var docNs = nsMatch.Success ? nsMatch.Groups[1].Value.Trim() : null;

            foreach (Match m in SectionRegex.Matches(text))
            {
                var secName = m.Groups[1].Value.Trim();
                allSections.Add((secName, m.Groups[2].Value, dir));
                definedSections.Add(secName);
                if (!string.IsNullOrEmpty(docNs))
                {
                    foreach (var prefix in new[] { "Resource", "CommandList", "CustomShader" })
                    {
                        if (secName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                            && secName.Length > prefix.Length
                            && secName[prefix.Length] != '\\')
                        {
                            definedSections.Add($"{prefix}\\{docNs}\\{secName[prefix.Length..]}");
                        }
                    }
                }
            }
        }

        var dynamicPaletteResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var declaredGlobals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var callableBodies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var computeCustomShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var commandListScopedComputeShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var commandListScopedResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, body, _) in allSections)
        {
            if (name.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                && Regex.IsMatch(body, @"^[ \t]*compute_scope\s*=\s*command_list\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                commandListScopedResources.Add(name);
            }
        }

        foreach (var (name, body, fileDir) in allSections)
        {
            foreach (Match pm in PaletteResRegex.Matches(body))
            {
                dynamicPaletteResources.Add(pm.Groups[1].Value.Trim());
            }

            if (name.Equals("Constants", StringComparison.OrdinalIgnoreCase))
            {
                foreach (Match gm in GlobalVarRegex.Matches(body))
                {
                    declaredGlobals.Add(gm.Groups[1].Value);
                }
            }

            if (name.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
            {
                callableBodies[name] = callableBodies.TryGetValue(name, out var prev)
                    ? prev + "\n" + body
                    : body;
            }

            if (name.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
            {
                var stripped = StripIniComments(body);
                if (Regex.IsMatch(stripped, @"^[ \t]*(?:cs\s*=\s*(?!null\b)\S+|dispatch\s*=)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    computeCustomShaders.Add(name);
                    var boundUavTargets = Regex.Matches(stripped, @"^[ \t]*cs-u\d+\s*=\s*(?:ref\s+|copy\s+)*([^\s;\r\n]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                        .Select(m => m.Groups[1].Value.Trim())
                        .Where(r => !r.Equals("null", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (boundUavTargets.Count > 0 && boundUavTargets.All(commandListScopedResources.Contains))
                    {
                        commandListScopedComputeShaders.Add(name);
                    }
                }

                // Validate referenced custom HLSL shaders.
                foreach (Match hm in HlslRefRegex.Matches(stripped))
                {
                    var stage = hm.Groups[1].Value.Trim().ToLowerInvariant();
                    var relPath = hm.Groups[2].Value.Trim();
                    if (!relPath.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var fullHlsl = Path.GetFullPath(Path.Combine(fileDir, relPath.Replace('/', Path.DirectorySeparatorChar)));
                    if (!File.Exists(fullHlsl))
                    {
                        continue; // Missing file is reported by file-reference check.
                    }

                    ValidateHlslFile(fullHlsl, stage, name, findings);
                }
            }
        }

        var hasIndependentIndexedOverride = allSections.Any(s =>
            s.Name.StartsWith("TextureOverride", StringComparison.OrdinalIgnoreCase)
            && Regex.IsMatch(StripIniComments(s.Body), @"^\s*match_indexed_draw\s*=\s*1\b", RegexOptions.IgnoreCase | RegexOptions.Multiline));

        // Check every section for dangling resources, dangling run= targets, undeclared variables,
        // RenderPass compute dispatches, and orphan handling=skip on 3D Draw overrides.
        foreach (var (name, body, _) in allSections)
        {
            if (name.StartsWith("ShaderRegex", StringComparison.OrdinalIgnoreCase))
            {
                if (hasIndependentIndexedOverride
                    && !name.Contains('.', StringComparison.Ordinal)
                    && Regex.IsMatch(StripIniComments(body), @"^\s*(?:pre\s+|post\s+)?[xyzw]\d+\s*=", RegexOptions.IgnoreCase | RegexOptions.Multiline))
                {
                    findings.Add(new DiagnosticFinding(
                        "v3-shaderregex-const-blocks-indexed-draw",
                        "warning",
                        $"段 [{name}] 主节包含 IniParams 常量赋值（xN/yN/zN/wN），会关闭 DX12 运行时独立 indexed-draw 快速路径并导致同 PSO 下的 match_indexed_draw = 1 覆盖被跳过。",
                        name,
                        "请将 IniParams 常量赋值移至 [Present] 调用的 CommandList 中，让 [ShaderRegex] 主节仅保留 shader_model。"));
                }
                continue;
            }

            var stripped = StripIniComments(body);

            // 1. Dangling Resource* references.
            foreach (Match rm in ResourceAssignRegex.Matches(stripped))
            {
                var targetRes = rm.Groups[1].Value.Trim();
                if (IsBuiltInResourceToken(targetRes) || dynamicPaletteResources.Contains(targetRes))
                {
                    continue;
                }

                if (targetRes.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                    && !definedSections.Contains(targetRes))
                {
                    findings.Add(new DiagnosticFinding(
                        "v3-dangling-resource-ref",
                        "error",
                        $"段 [{name}] 引用了未定义的资源 [{targetRes}]。",
                        name,
                        "请检查资源是否因缺失文件被剔除，或将其安全降级为 null。"));
                }
            }

            // 2. Dangling CommandList / CustomShader targets.
            foreach (Match runM in RunTargetRegex.Matches(stripped))
            {
                var targetSec = runM.Groups[1].Value.Trim();
                if (targetSec.Equals(Dx12ModService.SharedSetTexturesCommandListName, StringComparison.OrdinalIgnoreCase)
                    || targetSec.Equals(Dx12ModService.SharedTtlDrawCommandListName, StringComparison.OrdinalIgnoreCase)
                    || targetSec.Equals(Dx12ModService.SharedTtlBlendCustomShaderName, StringComparison.OrdinalIgnoreCase)
                    || targetSec.Equals(Dx12ModService.SharedRfxRunCommandListName, StringComparison.OrdinalIgnoreCase)
                    || targetSec.Equals(Dx12ModService.SharedRfxDrawCommandListName, StringComparison.OrdinalIgnoreCase)
                    || targetSec.Equals(Dx12ModService.SharedRfxResetCommandListName, StringComparison.OrdinalIgnoreCase)
                    || targetSec.Equals(Dx12ModService.SharedRfxCutoutPrepassCommandListName, StringComparison.OrdinalIgnoreCase)
                    || targetSec.Equals(Dx12ModService.SharedRfxGlowPostpassCommandListName, StringComparison.OrdinalIgnoreCase)
                    || targetSec.Equals(Dx12ModService.SharedKmcClearCommandListName, StringComparison.OrdinalIgnoreCase)
                    || targetSec.Equals(Dx12ModService.SharedKmcSetParamsCommandListName, StringComparison.OrdinalIgnoreCase)
                    || targetSec.Equals(Dx12ModService.SharedKmcApplyCommandListName, StringComparison.OrdinalIgnoreCase)
                    || targetSec.Equals(Dx12ModService.SharedKmcDrawCommandListName, StringComparison.OrdinalIgnoreCase)
                    || targetSec.Equals(Dx12ModService.SharedKmcResetCommandListName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if ((targetSec.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                     || targetSec.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
                    && !definedSections.Contains(targetSec))
                {
                    findings.Add(new DiagnosticFinding(
                        "v3-dangling-run-target",
                        "error",
                        $"段 [{name}] 调用了未定义的段落 [{targetSec}]。",
                        name,
                        "移除悬空的 run 调用或补齐目标 CommandList/CustomShader 定义。"));
                }
            }

            // 3. Undeclared $variable references (catches cross-namespace casing bugs & typos).
            if (!name.Equals("Constants", StringComparison.OrdinalIgnoreCase) && declaredGlobals.Count > 0)
            {
                var locals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match lm in LocalVarRegex.Matches(stripped))
                {
                    locals.Add(lm.Groups[1].Value);
                }

                var reportedVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match vm in VarTokenRegex.Matches(stripped))
                {
                    var vName = vm.Value;
                    if (!declaredGlobals.Contains(vName) && !locals.Contains(vName) && reportedVars.Add(vName))
                    {
                        findings.Add(new DiagnosticFinding(
                            "v3-undeclared-variable",
                            strictVariables ? "error" : "warning",
                            $"段 [{name}] 使用了未在 [Constants] 或 local 中声明的变量 {vName}。",
                            name,
                            $"在 [Constants] 中添加 global {vName} = 0，或核对变量命名空间拼写。"));
                    }
                }
            }

            // 3b. Unresolved cross-namespace variable references ($\other_ns\var) that evaluate to 0 when the external DX11 plugin is absent.
            var reportedCrossNsVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match cvm in UnresolvedCrossNsVarRegex.Matches(stripped))
            {
                var rawCrossVar = cvm.Value;
                if (rawCrossVar.Equals(Dx12ModService.SharedTtlEnabledVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedTtlAlphaVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedTtlCountVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedTtlStartVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedTtlBaseVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedTtlAutoVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedTtlHasMaskVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedTtlHasCutoutVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedTtlSplitSheerVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedTtlMaskChannelVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedTtlMaskInvertVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedTtlVVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedTtlThresholdVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedRfxPendingHasFxVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedRfxPendingHasGlowVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedRfxPendingBrightnessVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedRfxPendingInterpolateVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedRfxPendingHVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedRfxPendingSVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedRfxPendingVVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedRfxCountVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedRfxStartVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedRfxBaseVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedRfxAutoVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedRfxCutoutReadyVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedIsColorPassVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedIsOutlinePassVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcBlend1VarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcOp1VarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcStr1VarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcMaskOp1VarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcBlend2VarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcOp2VarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcStr2VarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcMaskOp2VarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcBlend3VarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcOp3VarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcStr3VarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcMaskOp3VarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcCountVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcStartVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcBaseVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedKmcAutoVarName, StringComparison.OrdinalIgnoreCase)
                    || rawCrossVar.Equals(Dx12ModService.SharedSkipLightMapVarName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (reportedCrossNsVars.Add(rawCrossVar))
                {
                    findings.Add(new DiagnosticFinding(
                        "v3-unresolved-namespace-var",
                        "error",
                        $"段 [{name}] 引用了未解析的外部跨命名空间变量 {rawCrossVar}（如第三方 DX11 Mod 管理器槽位开关），在 DX12 下恒为 0 会导致分支失效。",
                        name,
                        "移除外部管理器槽位条件包装或将该跨命名空间变量展平为本地 [Constants] 变量。"));
                }
            }

            // 3c. Untranslated XXMI v1.8.8 filter-slot bindings `ps-t[Filter...]` (unsupported by DX12 runtime).
            if (Regex.IsMatch(stripped, @"^[ \t]*(?:(?:pre|post)[ \t]+)?ps-t\[[^\]]+\][ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                findings.Add(new DiagnosticFinding(
                    "v3-untranslated-ps-filter-slot",
                    "error",
                    $"段 [{name}] 包含未翻译的 XXMI v1.8.8 滤镜贴图槽位语法 ps-t[Filter...]，DX12 运行时无法解析会导致贴图丢失。",
                    name,
                    "请将其转换为 Resource\\PB\\Diffuse|NormalMap|LightMap|MaterialMap + run = CommandList\\PB\\SetTextures。"));
            }

            // 4a. [Present] overlay composer cannot execute texture-bake compute dispatches
            // (self-contained Present UI text formatters writing StructuredBuffer with `dispatch = 1, 1, 1`
            // are natively executed by DX12ImmediatePresentGpuRunner).
            if (name.Equals("Present", StringComparison.OrdinalIgnoreCase))
            {
                var disallowedPresentCs = new HashSet<string>(
                    computeCustomShaders.Where(csName =>
                        !callableBodies.TryGetValue(csName, out var csBody)
                        || !Regex.IsMatch(csBody, @"^[ \t]*dispatch[ \t]*=[ \t]*1[ \t]*,[ \t]*1[ \t]*,[ \t]*1\b", RegexOptions.Multiline | RegexOptions.IgnoreCase)),
                    StringComparer.OrdinalIgnoreCase);
                var hitPresentCs = FindTransitiveComputeShader(stripped, callableBodies, disallowedPresentCs);
                if (hitPresentCs is not null)
                {
                    findings.Add(new DiagnosticFinding(
                        "v3-present-compute-dispatch",
                        "error",
                        $"[Present] 直接或间接调用了计算着色器 [{hitPresentCs}]；DX12 Present 2D 叠加层不支持执行 Compute Dispatch。",
                        name,
                        "请将该 Compute Dispatch 迁移至 [CommandList_PreSkin_*] 中执行。"));
                }
            }

            // 4b. 3D Draw TextureOverride checks: no persistent/RWTexture2D compute dispatches, no orphan handling=skip without draw.
            if (name.StartsWith("TextureOverride", StringComparison.OrdinalIgnoreCase)
                && !IsPreSkinSection(name, stripped))
            {
                var nonTransientCompute = new HashSet<string>(computeCustomShaders, StringComparer.OrdinalIgnoreCase);
                nonTransientCompute.ExceptWith(commandListScopedComputeShaders);
                var hitCompute = FindTransitiveComputeShader(stripped, callableBodies, nonTransientCompute);
                if (hitCompute is not null)
                {
                    findings.Add(new DiagnosticFinding(
                        "v3-draw-compute-dispatch",
                        "error",
                        $"3D 绘制段 [{name}] 直接或间接调用了非瞬态计算着色器 [{hitCompute}]（如 RWTexture2D 贴图烘烤或 ShapeKey）。",
                        name,
                        "请将该 Compute Dispatch 迁移至 [CommandList_PreSkin_*] 执行，避免逐 Pass 重复派发或状态冲突。"));
                }

                var hasSkip = Regex.IsMatch(stripped, @"^[ \t]*handling\s*=\s*skip\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                var hashMatch = Regex.Match(stripped, @"^[ \t]*hash\s*=\s*([0-9a-fA-F]{8,16})\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                var countMatch = Regex.Match(stripped, @"^[ \t]*match_index_count\s*=\s*(\d+)\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (hasSkip
                    && hashMatch.Success
                    && CharacterProfileService.IsSharedPostProcessQuadIbHash(hashMatch.Groups[1].Value)
                    && (!countMatch.Success || (int.TryParse(countMatch.Groups[1].Value, out var quadCnt) && quadCnt <= 6))
                    && !HasTransitiveDraw(stripped, callableBodies))
                {
                    findings.Add(new DiagnosticFinding(
                        "v3-global-quad-skip",
                        "error",
                        $"段 [{name}] 对 Unity 全局共享后处理 Quad 缓冲 ({hashMatch.Groups[1].Value.ToLowerInvariant()}) 设置了 handling = skip，会冻结游戏 Bloom/辉光渲染并导致跨角色界面残影。",
                        name,
                        "删除该段（或使用新版管理器修复/重新转换）。"));
                }

                var hasBindings = Regex.IsMatch(stripped, @"^[ \t]*(?:vb\d+|ib|ps-t\d+)\s*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (hasSkip && hasBindings && !HasTransitiveDraw(stripped, callableBodies))
                {
                    findings.Add(new DiagnosticFinding(
                        "v3-skip-missing-draw",
                        "error",
                        $"3D 绘制段 [{name}] 设置了 handling = skip 且绑定了缓冲区/贴图，但未执行任何 drawindexed / draw，会导致该部位直接消失。",
                        name,
                        "补齐对应的 drawindexed 调用，或移除非预期的资源绑定。"));
                }

                // 4c. Custom VB stream override (`vb1`/`vb2`) with custom sub-mesh `drawindexed` ranges but missing replacement `ib =`:
                //     Drawing custom vertex buffers with the vanilla game's Index Buffer scrambles triangles into exploded shards.
                var hasCustomVb12 = Regex.IsMatch(
                    stripped,
                    @"^[ \t]*vb[12]\s*=\s*(?:ref\s+|copy\s+|unless_null\s+)*Resource",
                    RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (hasSkip
                    && hasCustomVb12
                    && countMatch.Success
                    && int.TryParse(countMatch.Groups[1].Value, out var vanillaIdxCount)
                    && vanillaIdxCount > 0
                    && !HasTransitiveIbBinding(stripped, callableBodies))
                {
                    var firstMatch = Regex.Match(stripped, @"^[ \t]*match_first_index\s*=\s*(\d+)\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                    var vanillaFirst = firstMatch.Success && int.TryParse(firstMatch.Groups[1].Value, out var vf) ? vf : 0;
                    var (hasAutoDraw, maxDrawEnd, explicitDrawCount) = InspectTransitiveIndexedDrawBounds(stripped, callableBodies);
                    if (!hasAutoDraw && explicitDrawCount > 0 && maxDrawEnd != vanillaFirst + vanillaIdxCount)
                    {
                        findings.Add(new DiagnosticFinding(
                            "v3-missing-replacement-ib",
                            "error",
                            $"3D 绘制段 [{name}] 替换了自定义顶点流 (vb1/vb2) 并绘制了 {maxDrawEnd} 个索引（原版区间为 {vanillaFirst}..{vanillaFirst + vanillaIdxCount}），但未绑定替换索引缓冲 (ib = Resource...)，会导致使用原版 IB 索引自定义顶点引发全身爆面与贴图碎裂。",
                            name,
                            "请检查源 Mod 跨文件/跨命名空间 IB 资源引用是否完整，并用新版转换器重新转换。"));
                    }
                }
            }
        }

        return findings;
    }

    private static List<(string FilePath, string Text)> LoadIniTree(string entryIniPath)
    {
        var results = new List<(string, string)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        queue.Enqueue(entryIniPath);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!visited.Add(cur) || !File.Exists(cur))
            {
                continue;
            }

            var text = D3dxIniParser.DecodeUtf8(File.ReadAllBytes(cur));
            results.Add((cur, text));

            var dir = Path.GetDirectoryName(cur) ?? string.Empty;
            foreach (var (cmd, rawVal) in D3dxIniParser.ExtractFileReferences(text))
            {
                if (cmd.Equals("include", StringComparison.OrdinalIgnoreCase))
                {
                    var incPath = Path.GetFullPath(Path.Combine(dir, rawVal.Replace('/', Path.DirectorySeparatorChar)));
                    if (File.Exists(incPath))
                    {
                        queue.Enqueue(incPath);
                    }
                }
            }
        }

        return results;
    }

    private static void ValidateHlslFile(
        string fullHlslPath,
        string stage,
        string sectionName,
        List<DiagnosticFinding> findings)
    {
        var code = StripHlslCommentsAndStrings(File.ReadAllText(fullHlslPath));
        var fileName = Path.GetFileName(fullHlslPath);

        // 1. Balanced braces check.
        var depth = 0;
        foreach (var ch in code)
        {
            if (ch == '{') depth++;
            else if (ch == '}') depth--;
            if (depth < 0) break;
        }

        if (depth != 0)
        {
            findings.Add(new DiagnosticFinding(
                "v3-hlsl-unbalanced-braces",
                "error",
                $"自定义 HLSL 着色器 {fileName}（由 [{sectionName}] 引用）花括号不闭合。",
                sectionName,
                "检查 HLSL 转换或源码中的 '{' 与 '}' 配对。"));
        }

        // 2. Compute shaders in Unity D3D12 cannot rely on bound SamplerState tables (.Sample / .SampleLevel).
        // In multi-stage HLSL files (e.g. Text.hlsl with #ifdef PIXEL_SHADER / #ifdef COMPUTE_SHADER), strip non-CS stage blocks first.
        var csCodeToScan = stage == "cs"
            ? Regex.Replace(code, @"#ifdef\s+(?:PIXEL_SHADER|VERTEX_SHADER|GEOMETRY_SHADER)\b[\s\S]*?#endif\b", string.Empty, RegexOptions.IgnoreCase)
            : code;
        if (stage == "cs" && Regex.IsMatch(csCodeToScan, @"\.\s*Sample(?:Level|Grad|Bias|Cmp|CmpLevelZero)?\s*\("))
        {
            findings.Add(new DiagnosticFinding(
                "v3-hlsl-compute-sampler",
                "error",
                $"计算着色器 {fileName}（[{sectionName}]）使用了依赖 SamplerState 的 Sample/SampleLevel；Unity D3D12 计算根签名未绑定采样器表会导致运行期跳过。",
                sectionName,
                "改用 Texture2D.Load / GetDimensions 零采样器插值采样。"));
        }
    }

    private static string? FindTransitiveComputeShader(
        string body,
        IReadOnlyDictionary<string, string> callableBodies,
        IReadOnlySet<string> computeCustomShaders)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        EnqueueRuns(body, queue);

        while (queue.Count > 0)
        {
            var target = queue.Dequeue();
            if (!visited.Add(target)) continue;
            if (computeCustomShaders.Contains(target)) return target;
            if (callableBodies.TryGetValue(target, out var subBody))
            {
                EnqueueRuns(StripIniComments(subBody), queue);
            }
        }

        return null;
    }

    private static bool HasTransitiveDraw(
        string body,
        IReadOnlyDictionary<string, string> callableBodies)
    {
        if (DrawCallRegex.IsMatch(body)) return true;

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        EnqueueRuns(body, queue);

        while (queue.Count > 0)
        {
            var target = queue.Dequeue();
            if (!visited.Add(target)) continue;
            if (target.Equals(Dx12ModService.SharedTtlDrawCommandListName, StringComparison.OrdinalIgnoreCase)
                || target.Equals(Dx12ModService.SharedTtlBlendCustomShaderName, StringComparison.OrdinalIgnoreCase)
                || target.Equals(Dx12ModService.SharedRfxDrawCommandListName, StringComparison.OrdinalIgnoreCase)
                || target.Equals(Dx12ModService.SharedKmcDrawCommandListName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!callableBodies.TryGetValue(target, out var subBody)) continue;
            var stripped = StripIniComments(subBody);
            if (DrawCallRegex.IsMatch(stripped)) return true;
            EnqueueRuns(stripped, queue);
        }

        return false;
    }

    private static bool HasTransitiveIbBinding(
        string strippedBody,
        IReadOnlyDictionary<string, string> callableBodies)
    {
        static bool HasNonNullIb(string text) =>
            Regex.IsMatch(
                text,
                @"^[ \t]*(?:pre\s+|post\s+)?ib\s*=\s*(?:ref\s+|copy\s+|unless_null\s+)*(?!null\b)[^\s;\r\n]+",
                RegexOptions.Multiline | RegexOptions.IgnoreCase);

        if (HasNonNullIb(strippedBody)) return true;

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        EnqueueRuns(strippedBody, queue);

        while (queue.Count > 0)
        {
            var target = queue.Dequeue();
            if (!visited.Add(target)) continue;
            if (!callableBodies.TryGetValue(target, out var subBody)) continue;
            var subStripped = StripIniComments(subBody);
            if (HasNonNullIb(subStripped)) return true;
            EnqueueRuns(subStripped, queue);
        }

        return false;
    }

    private static (bool HasAutoDraw, int MaxDrawEnd, int ExplicitDrawCount) InspectTransitiveIndexedDrawBounds(
        string strippedBody,
        IReadOnlyDictionary<string, string> callableBodies)
    {
        var hasAuto = false;
        var maxEnd = 0;
        var explicitCount = 0;

        void ScanBody(string text)
        {
            if (Regex.IsMatch(text, @"^[ \t]*drawindexed\s*=\s*auto\b", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                || Regex.IsMatch(text, @"^[ \t]*\$\\PB\\(?:ttl|rfx|kmc)_auto\s*=\s*1\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                hasAuto = true;
            }

            foreach (Match km in Regex.Matches(text, @"^[ \t]*\$\\PB\\(?:ttl|rfx|kmc)_count\s*=\s*(\d+)\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                if (int.TryParse(km.Groups[1].Value, out var kCnt) && kCnt > 0)
                {
                    explicitCount++;
                    maxEnd = Math.Max(maxEnd, kCnt);
                }
            }

            foreach (Match dm in Regex.Matches(text, @"^[ \t]*drawindexed\s*=\s*(\d+)\s*,\s*(\d+)\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                if (int.TryParse(dm.Groups[1].Value, out var cnt) && int.TryParse(dm.Groups[2].Value, out var start))
                {
                    explicitCount++;
                    maxEnd = Math.Max(maxEnd, start + cnt);
                }
            }
        }

        ScanBody(strippedBody);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        EnqueueRuns(strippedBody, queue);

        while (queue.Count > 0)
        {
            var target = queue.Dequeue();
            if (!visited.Add(target)) continue;
            if (!callableBodies.TryGetValue(target, out var subBody)) continue;
            var subStripped = StripIniComments(subBody);
            ScanBody(subStripped);
            EnqueueRuns(subStripped, queue);
        }

        return (hasAuto, maxEnd, explicitCount);
    }

    private static void EnqueueRuns(string strippedBody, Queue<string> queue)
    {
        foreach (Match m in RunTargetRegex.Matches(strippedBody))
        {
            queue.Enqueue(m.Groups[1].Value.Trim());
        }
    }

    private static bool IsPreSkinSection(string name, string strippedBody) =>
        name.Contains("PreSkin", StringComparison.OrdinalIgnoreCase)
        || Regex.IsMatch(strippedBody, @"^[ \t]*(?:cs_hash|cs_preskin_command_list)\s*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    private static bool IsBuiltInResourceToken(string token) =>
        token.Equals("null", StringComparison.OrdinalIgnoreCase)
        || token.Equals("this", StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedFlatNormalResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedEmptyGlowResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedDiffuseResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedNormalMapResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedLightMapResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedMaterialMapResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedGlowMapResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedTtlMaskTexResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedTtlCutoutTexResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedRfxPendingMaskResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedRfxPendingGlowResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedKmcMc1ResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedKmcMask1ResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedKmcMc2ResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedKmcMask2ResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedKmcMc3ResourceName, StringComparison.OrdinalIgnoreCase)
        || token.Equals(Dx12ModService.SharedKmcMask3ResourceName, StringComparison.OrdinalIgnoreCase)
        || token.StartsWith("ps-", StringComparison.OrdinalIgnoreCase)
        || token.StartsWith("vs-", StringComparison.OrdinalIgnoreCase)
        || token.StartsWith("cs-", StringComparison.OrdinalIgnoreCase)
        || token.StartsWith("vb", StringComparison.OrdinalIgnoreCase)
        || token.Equals("ib", StringComparison.OrdinalIgnoreCase);

    private static string StripIniComments(string body)
    {
        var lines = body.Split(['\r', '\n']);
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith(';'))
            {
                lines[i] = string.Empty;
            }
        }

        return string.Join('\n', lines);
    }

    private static string StripHlslCommentsAndStrings(string code)
    {
        var noBlock = Regex.Replace(code, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        var noLine = Regex.Replace(noBlock, @"//[^\r\n]*", " ");
        return Regex.Replace(noLine, @"""(?:\\.|[^""\\])*""", "\"\"");
    }
}
