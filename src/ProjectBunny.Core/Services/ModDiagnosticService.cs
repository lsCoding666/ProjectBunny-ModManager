using System.Globalization;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed class ModDiagnosticService
{
    private static readonly Regex SectionRegex = new(
        @"^\[[ \t]*([^\]\r\n]+)[ \t]*\][ \t]*\r?\n(.*?)(?=^\[|\z)",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex GlobalDeclRegex = new(
        @"^[ \t]*global(?:[ \t]+persist)?[ \t]+(\$[A-Za-z0-9_]+)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DrawIndexedRegex = new(
        @"^drawindexed\s*=\s*(\d+)\s*,\s*(\d+)\s*,\s*(-?\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PsSlotRegex = new(
        @"^(ps-t\d+)\s*=\s*(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RunCmdRegex = new(
        @"^run\s*=\s*([^\s;]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly Dx12ModService _modService;
    private readonly CharacterProfileService _profileService;
    private readonly ModWardrobeService _wardrobeService;

    public ModDiagnosticService(
        Dx12ModService? modService = null,
        CharacterProfileService? profileService = null,
        ModWardrobeService? wardrobeService = null)
    {
        _modService = modService ?? new Dx12ModService(profileService: profileService);
        _profileService = profileService ?? new CharacterProfileService();
        _wardrobeService = wardrobeService ?? new ModWardrobeService(_modService);
    }

    public ModDiagnosticReport Diagnose(string gameDirectory, string modId)
    {
        var game = _modService.ValidateGameDirectory(gameDirectory);
        var allMods = _modService.ListMods(game);
        var mod = allMods.FirstOrDefault(m => m.Id.Equals(modId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"找不到 ID 为 {modId} 的 Mod。");

        var iniPath = Path.GetFullPath(Path.Combine(game, mod.IncludePath));
        var findings = new List<DiagnosticFinding>();
        if (!File.Exists(iniPath))
        {
            findings.Add(new DiagnosticFinding(
                "missing-entry-ini",
                "error",
                $"找不到入口 INI：{mod.IncludePath}",
                Suggestion: "请重新安装该 Mod 或检查文件路径。"));
            return new ModDiagnosticReport(mod.Id, mod.Name, mod.IncludePath, mod.Enabled, mod.IsV3PreSkin, null, 1, 0, findings);
        }

        var iniText = D3dxIniParser.DecodeUtf8(File.ReadAllBytes(iniPath));
        var iniDir = Path.GetDirectoryName(iniPath) ?? game;
        var sections = ParseSections(iniText);
        var skinMatch = _profileService.IdentifyModSkin(iniText);

        if (skinMatch is not null)
        {
            findings.Add(new DiagnosticFinding(
                "profile-match",
                "info",
                $"已匹配皮肤指纹：{skinMatch.CharacterName} / {skinMatch.SkinName}（{skinMatch.GameVersion}），覆盖部位：{string.Join(", ", skinMatch.MatchedPartIds)}"));
        }
        else
        {
            findings.Add(new DiagnosticFinding(
                "profile-unmatched",
                "info",
                "未命中内置角色皮肤指纹库。",
                Suggestion: "可使用 pbmm profile extract 将该 Mod 沉淀为该角色对应皮肤的标准指纹。"));
        }

        // 1. Check duplicate global declarations in [Constants].
        var seenGlobals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, body) in sections.Where(s => s.Name.Equals("Constants", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (Match m in GlobalDeclRegex.Matches(body))
            {
                var v = m.Groups[1].Value;
                if (!seenGlobals.Add(v))
                {
                    findings.Add(new DiagnosticFinding(
                        "v3-duplicate-global",
                        "warning",
                        $"[Constants] 中存在重复的全局变量声明：{v}",
                        name,
                        "合并多个子 INI 时请去重重复的 global 声明（如 $active）。"));
                }
            }
        }

        // 2. Check PreSkin rules: no handling=skip, no duplicate match_cs_t0_hash.
        var preskinT0Counts = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, body) in sections)
        {
            if (name.StartsWith("TextureOverride", StringComparison.OrdinalIgnoreCase)
                && IsPreSkinSection(name, body))
            {
                if (Regex.IsMatch(body, @"^[ \t]*handling[ \t]*=[ \t]*skip\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    findings.Add(new DiagnosticFinding(
                        "v3-preskin-skip",
                        "error",
                        $"PreSkin 段 [{name}] 包含禁止的 handling = skip，会导致 DXR 光追 BLAS 读到未初始化垃圾坐标并暴涨 GPU 耗时。",
                        name,
                        "移除 PreSkin 段的 handling = skip，仅在 Draw 段执行替换。"));
                }

                var t0Match = Regex.Match(body, @"^[ \t]*match_cs_t0_hash[ \t]*=[ \t]*([0-9a-f]{8,16})\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (t0Match.Success)
                {
                    var t0 = t0Match.Groups[1].Value.ToLowerInvariant();
                    if (!preskinT0Counts.TryGetValue(t0, out var list))
                    {
                        list = [];
                        preskinT0Counts[t0] = list;
                    }
                    list.Add(name);
                }
            }

            // 3. Check compute_scope = command_list without compute_full_write = 1.
            if (name.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                && Regex.IsMatch(body, @"^[ \t]*compute_scope[ \t]*=[ \t]*command_list\b", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                && !Regex.IsMatch(body, @"^[ \t]*compute_full_write[ \t]*=[ \t]*1\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                findings.Add(new DiagnosticFinding(
                    "v3-missing-compute-full-write",
                    "warning",
                    $"瞬态计算输出缓冲 [{name}] 设置了 compute_scope = command_list 但缺少 compute_full_write = 1，可能导致每帧重建资源卡顿。",
                    name,
                    "在该 Resource 段添加 compute_full_write = 1。"));
            }
        }

        foreach (var (t0, secNames) in preskinT0Counts.Where(kv => kv.Value.Count > 1))
        {
            findings.Add(new DiagnosticFinding(
                "v3-duplicate-preskin",
                "error",
                $"同一个 VB 输入 match_cs_t0_hash = {t0} 声明了 {secNames.Count} 份 PreSkin：{string.Join(", ", secNames)}。",
                secNames[0],
                "v3 单次 PreSkin 准则要求每个独立顶点缓冲只声明 1 份 [TextureOverride_PreSkin_*]。"));
        }

        // 4. Check file references (missing assets & forward slashes in include=).
        foreach (var (cmd, rawVal) in D3dxIniParser.ExtractFileReferences(iniText))
        {
            if (cmd.Equals("include", StringComparison.OrdinalIgnoreCase) && rawVal.Contains('/'))
            {
                findings.Add(new DiagnosticFinding(
                    "v3-forward-slash-include",
                    "error",
                    $"include 路径包含正斜杠 '/'：{rawVal}，d3d12.dll 的 PathRemoveFileSpecW 无法正确解析目录。",
                    Suggestion: $"将路径中的 '/' 替换为 Windows 反斜杠 '\\'。"));
            }

            if (cmd.EndsWith("s", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(Path.GetExtension(rawVal)))
            {
                continue;
            }

            var resolved = Path.GetFullPath(Path.Combine(iniDir, rawVal.Replace('/', Path.DirectorySeparatorChar)));
            var exists = cmd.Equals("include_recursive", StringComparison.OrdinalIgnoreCase)
                ? Directory.Exists(resolved)
                : File.Exists(resolved);
            if (!exists)
            {
                findings.Add(new DiagnosticFinding(
                    "missing-referenced-file",
                    "error",
                    $"INI 引用的文件或目录不存在：{cmd} = {rawVal}",
                    Suggestion: "检查 Mod 资产是否完整或路径是否拼写错误。"));
            }
        }

        // 5. Deep static compiler lint (dangling Resource/CommandList, RenderPass compute dispatches,
        //    undeclared $variables, orphan handling=skip without draw, and DX12 HLSL rules).
        findings.AddRange(PortIniValidator.Validate(iniPath, strictVariables: false));

        // 6. Check active conflicts with other enabled mods.
        var conflicts = _modService.FindConflictingMods(game, mod, allMods);
        foreach (var c in conflicts)
        {
            findings.Add(new DiagnosticFinding(
                "active-mod-conflict",
                "warning",
                $"与当前已启用的 Mod「{c.Name}」({c.Id}) 存在同皮肤或共享目标哈希冲突。",
                Suggestion: "如需保留两边部件，请使用 Part 级混搭（Mix）功能合并，避免同部位双挂爆模。"));
        }

        var errors = findings.Count(f => f.Severity == "error");
        var warnings = findings.Count(f => f.Severity == "warning");

        return new ModDiagnosticReport(
            mod.Id,
            mod.Name,
            mod.IncludePath,
            mod.Enabled,
            mod.IsV3PreSkin,
            skinMatch,
            errors,
            warnings,
            findings);
    }

    public ModExplainReport Explain(
        string gameDirectory,
        string modId,
        IReadOnlyDictionary<string, double>? variableOverrides = null)
    {
        var game = _modService.ValidateGameDirectory(gameDirectory);
        var allMods = _modService.ListMods(game);
        var mod = allMods.FirstOrDefault(m => m.Id.Equals(modId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"找不到 ID 为 {modId} 的 Mod。");

        var iniPath = Path.GetFullPath(Path.Combine(game, mod.IncludePath));
        if (!File.Exists(iniPath))
        {
            throw new InvalidOperationException($"找不到入口 INI：{mod.IncludePath}");
        }

        var iniText = D3dxIniParser.DecodeUtf8(File.ReadAllBytes(iniPath));
        var iniDir = Path.GetDirectoryName(iniPath) ?? game;
        var sections = ParseSections(iniText);
        var skinMatch = _profileService.IdentifyModSkin(iniText);
        var skinProfile = skinMatch is not null ? _profileService.GetSkin(skinMatch.CharacterId, skinMatch.SkinId) : null;

        // Build effective variable table from Wardrobe snapshot + explicit overrides.
        var vars = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var wardrobe = _wardrobeService.LoadWardrobe(game, modId);
        foreach (var v in wardrobe.Variables)
        {
            vars[v.Name] = v.CurrentValue;
        }
        if (variableOverrides is not null)
        {
            foreach (var (k, val) in variableOverrides)
            {
                var key = k.StartsWith('$') ? k : "$" + k;
                vars[key] = val;
            }
        }

        // Index resources and command lists for lookup during evaluation.
        var resourceFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var commandLists = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, body) in sections)
        {
            if (name.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
            {
                var fn = Regex.Match(body, @"^[ \t]*filename[ \t]*=[ \t]*([^;\r\n]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (fn.Success)
                {
                    resourceFiles[name] = fn.Groups[1].Value.Trim().Trim('"');
                }
            }
            else if (name.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase))
            {
                commandLists[name] = body;
            }
        }

        var drawReports = new List<ExplainedDrawSection>();
        foreach (var (name, body) in sections)
        {
            if (!name.StartsWith("TextureOverride", StringComparison.OrdinalIgnoreCase) || IsPreSkinSection(name, body))
            {
                continue;
            }

            var hashMatch = Regex.Match(body, @"^[ \t]*hash[ \t]*=[ \t]*([0-9a-f]{8,16})\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            var targetHash = hashMatch.Success ? hashMatch.Groups[1].Value.ToLowerInvariant() : null;
            var firstMatch = Regex.Match(body, @"^[ \t]*match_first_index[ \t]*=[ \t]*(\d+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            var countMatch = Regex.Match(body, @"^[ \t]*match_index_count[ \t]*=[ \t]*(\d+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            int? firstIdx = firstMatch.Success && int.TryParse(firstMatch.Groups[1].Value, out var f) ? f : null;
            int? countIdx = countMatch.Success && int.TryParse(countMatch.Groups[1].Value, out var c) ? c : null;

            string? partId = null;
            if (skinProfile is not null && !string.IsNullOrWhiteSpace(targetHash))
            {
                partId = skinProfile.Parts.FirstOrDefault(p =>
                    p.Dx12IbHash.Equals(targetHash, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(p.Dx12Vb1Hash) && p.Dx12Vb1Hash.Equals(targetHash, StringComparison.OrdinalIgnoreCase)))?.PartId;
            }

            var activeDraws = new List<ExplainedDrawCall>();
            var boundTextures = new Dictionary<string, ExplainedTextureBinding>(StringComparer.OrdinalIgnoreCase);
            var skippedBranches = new List<ExplainedSkippedBranch>();
            var handlingSkip = false;

            EvaluateBlock(
                body,
                vars,
                commandLists,
                resourceFiles,
                iniDir,
                activeDraws,
                boundTextures,
                skippedBranches,
                ref handlingSkip,
                depth: 0,
                conditionContext: null);

            drawReports.Add(new ExplainedDrawSection(
                name,
                partId,
                targetHash,
                firstIdx,
                countIdx,
                handlingSkip,
                activeDraws,
                boundTextures.Values.OrderBy(t => t.Slot, StringComparer.OrdinalIgnoreCase).ToList(),
                skippedBranches));
        }

        return new ModExplainReport(
            mod.Id,
            mod.Name,
            mod.Character,
            skinMatch,
            vars,
            drawReports);
    }

    private sealed class BranchFrame
    {
        public bool ParentActive { get; init; }
        public bool AnyBranchTaken { get; set; }
        public bool CurrentActive { get; set; }
        public string Condition { get; set; } = string.Empty;
        public int SkippedDraws { get; set; }
    }

    private static void EvaluateBlock(
        string body,
        Dictionary<string, double> vars,
        Dictionary<string, string> commandLists,
        Dictionary<string, string> resourceFiles,
        string iniDir,
        List<ExplainedDrawCall> activeDraws,
        Dictionary<string, ExplainedTextureBinding> boundTextures,
        List<ExplainedSkippedBranch> skippedBranches,
        ref bool handlingSkip,
        int depth,
        string? conditionContext)
    {
        if (depth > 6) return;

        var stack = new Stack<BranchFrame>();
        bool IsActive() => stack.Count == 0 || stack.Peek().CurrentActive;

        foreach (var rawLine in body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = StripComment(rawLine).Trim();
            if (string.IsNullOrEmpty(line)) continue;

            if (line.StartsWith("if ", StringComparison.OrdinalIgnoreCase) || line.StartsWith("if\t", StringComparison.OrdinalIgnoreCase))
            {
                var condExpr = line[2..].Trim();
                var parentActive = IsActive();
                var condValue = parentActive && EvaluateCondition(condExpr, vars);
                stack.Push(new BranchFrame
                {
                    ParentActive = parentActive,
                    AnyBranchTaken = condValue,
                    CurrentActive = condValue,
                    Condition = condExpr
                });
                continue;
            }

            if (line.StartsWith("elif ", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("else if ", StringComparison.OrdinalIgnoreCase))
            {
                if (stack.Count == 0) continue;
                var frame = stack.Peek();
                FlushSkippedIfNeeded(frame, skippedBranches);

                var condExpr = line.StartsWith("elif", StringComparison.OrdinalIgnoreCase)
                    ? line[4..].Trim()
                    : line[7..].Trim();
                var condValue = frame.ParentActive && !frame.AnyBranchTaken && EvaluateCondition(condExpr, vars);
                frame.CurrentActive = condValue;
                if (condValue) frame.AnyBranchTaken = true;
                frame.Condition = condExpr;
                frame.SkippedDraws = 0;
                continue;
            }

            if (line.Equals("else", StringComparison.OrdinalIgnoreCase))
            {
                if (stack.Count == 0) continue;
                var frame = stack.Peek();
                FlushSkippedIfNeeded(frame, skippedBranches);

                frame.CurrentActive = frame.ParentActive && !frame.AnyBranchTaken;
                if (frame.CurrentActive) frame.AnyBranchTaken = true;
                frame.Condition = $"else (not {frame.Condition})";
                frame.SkippedDraws = 0;
                continue;
            }

            if (line.Equals("endif", StringComparison.OrdinalIgnoreCase))
            {
                if (stack.Count == 0) continue;
                var frame = stack.Pop();
                FlushSkippedIfNeeded(frame, skippedBranches);
                continue;
            }

            var drawMatch = DrawIndexedRegex.Match(line);
            if (drawMatch.Success)
            {
                if (IsActive())
                {
                    var ctx = stack.Count > 0
                        ? string.Join(" && ", stack.Reverse().Select(f => f.Condition))
                        : conditionContext;
                    activeDraws.Add(new ExplainedDrawCall(
                        int.Parse(drawMatch.Groups[1].Value, CultureInfo.InvariantCulture),
                        int.Parse(drawMatch.Groups[2].Value, CultureInfo.InvariantCulture),
                        int.Parse(drawMatch.Groups[3].Value, CultureInfo.InvariantCulture),
                        ctx));
                }
                else if (stack.Count > 0)
                {
                    stack.Peek().SkippedDraws++;
                }
                continue;
            }

            if (!IsActive()) continue;

            if (Regex.IsMatch(line, @"^handling\s*=\s*skip\b", RegexOptions.IgnoreCase))
            {
                handlingSkip = true;
                continue;
            }

            var psMatch = PsSlotRegex.Match(line);
            if (psMatch.Success)
            {
                var slot = psMatch.Groups[1].Value.ToLowerInvariant();
                var rhs = psMatch.Groups[2].Value.Trim();
                var resName = rhs.StartsWith("ref ", StringComparison.OrdinalIgnoreCase) ? rhs[4..].Trim() : rhs;
                resourceFiles.TryGetValue(resName, out var relFile);
                var exists = !string.IsNullOrWhiteSpace(relFile)
                    && File.Exists(Path.GetFullPath(Path.Combine(iniDir, relFile.Replace('/', Path.DirectorySeparatorChar))));
                boundTextures[slot] = new ExplainedTextureBinding(slot, resName, relFile, exists);
                continue;
            }

            var runMatch = RunCmdRegex.Match(line);
            if (runMatch.Success)
            {
                var targetCmd = runMatch.Groups[1].Value.Trim();
                if (commandLists.TryGetValue(targetCmd, out var cmdBody))
                {
                    var ctx = stack.Count > 0
                        ? string.Join(" && ", stack.Reverse().Select(f => f.Condition))
                        : conditionContext;
                    EvaluateBlock(
                        cmdBody,
                        vars,
                        commandLists,
                        resourceFiles,
                        iniDir,
                        activeDraws,
                        boundTextures,
                        skippedBranches,
                        ref handlingSkip,
                        depth + 1,
                        ctx);
                }
            }
        }
    }

    private static void FlushSkippedIfNeeded(BranchFrame frame, List<ExplainedSkippedBranch> skippedBranches)
    {
        if (frame.ParentActive && !frame.CurrentActive && frame.SkippedDraws > 0)
        {
            skippedBranches.Add(new ExplainedSkippedBranch(
                frame.Condition,
                frame.SkippedDraws,
                $"条件 `{frame.Condition}` 为假，跳过了 {frame.SkippedDraws} 条 drawindexed"));
        }
    }

    public static bool EvaluateCondition(string expression, IReadOnlyDictionary<string, double> vars)
    {
        var expr = expression.Trim();
        if (string.IsNullOrEmpty(expr)) return false;

        // Split OR (||) first (lowest precedence).
        var orParts = SplitTopLevel(expr, "||");
        if (orParts.Count > 1)
        {
            return orParts.Any(part => EvaluateCondition(part, vars));
        }

        // Split AND (&&).
        var andParts = SplitTopLevel(expr, "&&");
        if (andParts.Count > 1)
        {
            return andParts.All(part => EvaluateCondition(part, vars));
        }

        // Strip enclosing parentheses if balanced.
        if (expr.StartsWith('(') && expr.EndsWith(')') && IsOuterParenthesized(expr))
        {
            return EvaluateCondition(expr[1..^1], vars);
        }

        // Unary negation.
        if (expr.StartsWith('!') && !expr.StartsWith("!=", StringComparison.Ordinal))
        {
            return !EvaluateCondition(expr[1..], vars);
        }

        // Binary comparison.
        string[] ops = ["==", "!=", "<=", ">=", "<", ">"];
        foreach (var op in ops)
        {
            var idx = expr.IndexOf(op, StringComparison.Ordinal);
            if (idx > 0)
            {
                var lhs = ResolveOperand(expr[..idx].Trim(), vars);
                var rhs = ResolveOperand(expr[(idx + op.Length)..].Trim(), vars);
                return op switch
                {
                    "==" => Math.Abs(lhs - rhs) < 1e-6,
                    "!=" => Math.Abs(lhs - rhs) >= 1e-6,
                    "<=" => lhs <= rhs + 1e-6,
                    ">=" => lhs >= rhs - 1e-6,
                    "<" => lhs < rhs - 1e-6,
                    ">" => lhs > rhs + 1e-6,
                    _ => false
                };
            }
        }

        // Single variable or literal truthiness.
        return Math.Abs(ResolveOperand(expr, vars)) > 1e-6;
    }

    private static double ResolveOperand(string token, IReadOnlyDictionary<string, double> vars)
    {
        if (token.StartsWith('$'))
        {
            if (vars.TryGetValue(token, out var v)) return v;
            // Handle namespaced or shader-pass variables (e.g. ps, $active0) cleanly.
            return 0d;
        }
        if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var literal))
        {
            return literal;
        }
        if (vars.TryGetValue("$" + token, out var byBare))
        {
            return byBare;
        }
        return 0d;
    }

    private static List<string> SplitTopLevel(string expr, string op)
    {
        var result = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i <= expr.Length - op.Length; i++)
        {
            var ch = expr[i];
            if (ch == '(') depth++;
            else if (ch == ')') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && expr.AsSpan(i, op.Length).SequenceEqual(op))
            {
                result.Add(expr[start..i].Trim());
                i += op.Length - 1;
                start = i + 1;
            }
        }
        if (result.Count > 0)
        {
            result.Add(expr[start..].Trim());
        }
        return result;
    }

    private static bool IsOuterParenthesized(string expr)
    {
        var depth = 0;
        for (var i = 0; i < expr.Length; i++)
        {
            if (expr[i] == '(') depth++;
            else if (expr[i] == ')') depth--;
            if (depth == 0 && i < expr.Length - 1) return false;
        }
        return depth == 0;
    }

    private static string StripComment(string line)
    {
        var idx = line.IndexOf(';');
        return idx >= 0 ? line[..idx] : line;
    }

    private static bool IsPreSkinSection(string name, string body) =>
        name.Contains("PreSkin", StringComparison.OrdinalIgnoreCase)
        || Regex.IsMatch(body, @"^[ \t]*(?:cs_preskin_command_list|cs_palette_srv_slot)[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    private static List<(string Name, string Body)> ParseSections(string iniText)
    {
        var list = new List<(string, string)>();
        foreach (Match m in SectionRegex.Matches(iniText))
        {
            list.Add((m.Groups[1].Value.Trim(), m.Groups[2].Value));
        }
        return list;
    }
}
