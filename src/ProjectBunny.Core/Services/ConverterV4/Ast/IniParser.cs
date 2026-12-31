using System.Text;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.Converter;

namespace ProjectBunny.Core.Services.ConverterV4.Ast;

public static class IniParser
{
    private static readonly Regex VarDeclRegex = new(
        @"^(?<mods>(?:(?:global|persist|local)\s+)+)(?<var>\$[^\s=;]+)(?:\s*=\s*(?<val>.*))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DrawCmdRegex = new(
        @"^(?:(?<phase>pre|post)\s+)?(?<cmd>drawindexed|drawindexedinstanced|draw|dispatch)\s*=\s*(?<args>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RunCmdRegex = new(
        @"^(?:(?<phase>pre|post)\s+)?run\s*=\s*(?<target>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ClearCmdRegex = new(
        @"^(?:(?<phase>pre|post)\s+)?clear\s*=\s*(?<args>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DecoratorLineRegex = new(
        @"^[A-Za-z0-9_ \t]*[-=_*~]{4,}[A-Za-z0-9_ \t-=_*~]*$",
        RegexOptions.Compiled);

    public static IniDocumentNode Parse(string iniText, string sourcePath)
    {
        var normalized = (iniText ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        var rawLines = normalized.Split('\n');
        var baseDir = Dx11IniSyntax.GetPosixParent(sourcePath);

        var diagnostics = new List<IniParseDiagnostic>();
        var headerStmts = new List<IniStmtNode>();
        var sections = new List<IniSectionNode>();
        string? declaredNamespace = null;

        var i = 0;
        // Parse file-level header statements before first [Section] (e.g. `namespace = Author\Mod`).
        while (i < rawLines.Length)
        {
            if (IsSlashCommentedSectionHeader(rawLines[i]))
            {
                i++;
                while (i < rawLines.Length)
                {
                    if (IsSlashCommentedSectionHeader(rawLines[i]))
                    {
                        i++;
                        continue;
                    }
                    var skipProbe = StripInlineComment(rawLines[i]).Trim();
                    if (IsSectionHeader(skipProbe, out _))
                    {
                        break;
                    }
                    i++;
                }
                continue;
            }

            var trimmed = StripInlineComment(rawLines[i]).Trim();
            if (IsSectionHeader(trimmed, out _))
            {
                break;
            }

            if (!string.IsNullOrEmpty(trimmed) && !IsCommentLine(trimmed))
            {
                var lineNo = i + 1;
                var stmt = ParseSingleStatement(trimmed, lineNo, sourcePath, diagnostics, inKeyOrConstantsSection: false);
                if (stmt is IniAssignmentStmt assign
                    && assign.LeftTarget.Equals("namespace", StringComparison.OrdinalIgnoreCase))
                {
                    declaredNamespace = assign.RightRawValue.Trim();
                }
                if (stmt is not null)
                {
                    headerStmts.Add(stmt);
                }
            }
            i++;
        }

        // Parse sections
        while (i < rawLines.Length)
        {
            var headerTrim = StripInlineComment(rawLines[i]).Trim();
            if (!IsSectionHeader(headerTrim, out var secName))
            {
                i++;
                continue;
            }

            var secStartLine = i + 1;
            var kind = ClassifySectionKind(secName);
            i++;

            var bodyStartIdx = i;
            while (i < rawLines.Length)
            {
                if (IsSlashCommentedSectionHeader(rawLines[i]))
                {
                    break;
                }
                var probe = StripInlineComment(rawLines[i]).Trim();
                // Note: ShaderRegex*.Pattern sections may contain regex character classes `[0-9]` at start of line!
                if (IsRawRegexPayloadSection(kind))
                {
                    if (IsSectionHeader(probe, out var candidateNext) && LooksLikeReal3dMigotoSectionName(candidateNext))
                    {
                        break;
                    }
                }
                else if (IsSectionHeader(probe, out _))
                {
                    break;
                }
                i++;
            }

            var bodyEndIdx = i;
            var secEndLine = Math.Max(secStartLine, bodyEndIdx);
            var sliceCount = bodyEndIdx - bodyStartIdx;

            // Skip any lines belonging to a `//[DisabledSection]` block until the next active `[Section]` header.
            if (i < rawLines.Length && IsSlashCommentedSectionHeader(rawLines[i]))
            {
                i++;
                while (i < rawLines.Length)
                {
                    if (IsSlashCommentedSectionHeader(rawLines[i]))
                    {
                        i++;
                        continue;
                    }
                    var skipProbe = StripInlineComment(rawLines[i]).Trim();
                    if (IsSectionHeader(skipProbe, out _))
                    {
                        break;
                    }
                    i++;
                }
            }

            if (IsRawPayloadSection(secName, kind, rawLines, bodyStartIdx, sliceCount))
            {
                var rawPayload = string.Join("\n", rawLines, bodyStartIdx, sliceCount);
                var payloadStmts = new List<IniStmtNode>();
                if (!string.IsNullOrWhiteSpace(rawPayload))
                {
                    payloadStmts.Add(new IniRawPayloadStmt(secStartLine + 1, rawPayload));
                }
                sections.Add(new IniSectionNode(secName, kind, secStartLine, secEndLine, payloadStmts, rawPayload));
                continue;
            }

            var stmts = ParseBlockStatements(
                rawLines,
                bodyStartIdx,
                bodyEndIdx,
                sourcePath,
                secName,
                kind,
                diagnostics);
            List<string>? commentLines = null;
            if (kind == IniSectionKind.TextureOverride)
            {
                for (var ci = bodyStartIdx; ci < bodyEndIdx; ci++)
                {
                    var cTrim = rawLines[ci].Trim();
                    if (cTrim.Length > 1 && cTrim[0] == ';')
                    {
                        commentLines ??= [];
                        commentLines.Add(cTrim);
                    }
                }
            }
            sections.Add(new IniSectionNode(secName, kind, secStartLine, secEndLine, stmts, CommentLines: commentLines));
        }

        return new IniDocumentNode(
            SourcePath: sourcePath,
            BaseDirPosix: baseDir,
            DeclaredNamespace: declaredNamespace,
            HeaderStatements: headerStmts,
            Sections: sections,
            Diagnostics: diagnostics);
    }

    public static string FormatDocument(IniDocumentNode doc, bool preferConditionAst = false)
    {
        var sb = new StringBuilder();
        foreach (var h in doc.HeaderStatements)
        {
            FormatStmt(sb, h, indent: 0, preferConditionAst);
        }
        if (doc.HeaderStatements.Count > 0 && doc.Sections.Count > 0)
        {
            sb.Append('\n');
        }

        for (var s = 0; s < doc.Sections.Count; s++)
        {
            var sec = doc.Sections[s];
            sb.Append('[').Append(sec.Name).Append("]\n");
            if (sec.RawPayloadBody is not null)
            {
                if (sec.RawPayloadBody.Length > 0)
                {
                    sb.Append(sec.RawPayloadBody);
                    if (!sec.RawPayloadBody.EndsWith('\n')) sb.Append('\n');
                }
            }
            else
            {
                foreach (var stmt in sec.Statements)
                {
                    FormatStmt(sb, stmt, indent: 0, preferConditionAst);
                }
            }
            if (s + 1 < doc.Sections.Count)
            {
                sb.Append('\n');
            }
        }
        return sb.ToString();
    }

    public static string FormatSection(IniSectionNode section, bool preferConditionAst = false)
    {
        var sb = new StringBuilder();
        sb.Append('[').Append(section.Name).Append("]\n");
        sb.Append(FormatSectionBody(section, preferConditionAst));
        return sb.ToString();
    }

    public static string FormatSectionBody(IniSectionNode section, bool preferConditionAst = false)
    {
        var sb = new StringBuilder();
        if (section.RawPayloadBody is not null)
        {
            if (section.RawPayloadBody.Length > 0)
            {
                sb.Append(section.RawPayloadBody);
                if (!section.RawPayloadBody.EndsWith('\n')) sb.Append('\n');
            }
        }
        else
        {
            foreach (var stmt in section.Statements)
            {
                FormatStmt(sb, stmt, indent: 0, preferConditionAst);
            }
        }
        return sb.ToString();
    }

    private static void FormatStmt(StringBuilder sb, IniStmtNode stmt, int indent, bool preferConditionAst)
    {
        var pad = indent > 0 ? new string(' ', indent * 4) : string.Empty;
        switch (stmt)
        {
            case IniVarDeclStmt vd:
            {
                sb.Append(pad);
                if (vd.IsGlobal) sb.Append("global ");
                if (vd.IsPersist) sb.Append("persist ");
                if (vd.IsLocal) sb.Append("local ");
                sb.Append(vd.VariableName);
                if (!string.IsNullOrEmpty(vd.InitialValueExpr))
                {
                    sb.Append(" = ").Append(vd.InitialValueExpr);
                }
                sb.Append('\n');
                break;
            }
            case IniAssignmentStmt a:
            {
                sb.Append(pad);
                if (a.Phase == IniStmtPhase.Pre) sb.Append("pre ");
                else if (a.Phase == IniStmtPhase.Post) sb.Append("post ");
                sb.Append(a.LeftTarget).Append(" = ").Append(a.RightRawValue).Append('\n');
                break;
            }
            case IniRunStmt r:
            {
                sb.Append(pad);
                if (r.Phase == IniStmtPhase.Pre) sb.Append("pre ");
                else if (r.Phase == IniStmtPhase.Post) sb.Append("post ");
                sb.Append("run = ").Append(r.TargetSection).Append('\n');
                break;
            }
            case IniDrawStmt d:
            {
                sb.Append(pad);
                if (d.Phase == IniStmtPhase.Pre) sb.Append("pre ");
                else if (d.Phase == IniStmtPhase.Post) sb.Append("post ");
                sb.Append(d.DrawCommand).Append(" = ").Append(d.ArgumentsRaw).Append('\n');
                break;
            }
            case IniClearStmt c:
            {
                sb.Append(pad);
                if (c.Phase == IniStmtPhase.Pre) sb.Append("pre ");
                else if (c.Phase == IniStmtPhase.Post) sb.Append("post ");
                sb.Append("clear = ").Append(c.ArgumentsRaw).Append('\n');
                break;
            }
            case IniIfChainStmt ic:
            {
                for (var b = 0; b < ic.Branches.Count; b++)
                {
                    var br = ic.Branches[b];
                    var condText = preferConditionAst && br.ConditionAst is not null
                        ? IniExprPrinter.Print(br.ConditionAst)
                        : br.ConditionRaw;
                    if (b == 0)
                    {
                        sb.Append(pad).Append("if ").Append(condText ?? "1").Append('\n');
                    }
                    else if (condText is not null)
                    {
                        sb.Append(pad).Append("elif ").Append(condText).Append('\n');
                    }
                    else
                    {
                        sb.Append(pad).Append("else\n");
                    }

                    foreach (var child in br.Body)
                    {
                        FormatStmt(sb, child, indent + 1, preferConditionAst);
                    }
                }
                sb.Append(pad).Append("endif\n");
                break;
            }
            case IniRawPayloadStmt raw:
            {
                sb.Append(raw.RawText);
                if (!raw.RawText.EndsWith('\n')) sb.Append('\n');
                break;
            }
            case IniUnknownStmt unk:
            {
                sb.Append(pad).Append("; [AST-Unknown] ").Append(unk.RawText).Append('\n');
                break;
            }
        }
    }

    private sealed class FrameBuilder
    {
        public int StartLine { get; init; }
        public bool PromotedFromOrphanElif { get; init; }
        public List<(int Line, string? CondRaw, IniExprNode? CondAst, List<IniStmtNode> Stmts)> Branches { get; } = [];
    }

    private static List<IniStmtNode> ParseBlockStatements(
        string[] rawLines,
        int startIdx,
        int endIdx,
        string sourcePath,
        string sectionName,
        IniSectionKind kind,
        List<IniParseDiagnostic> diagnostics)
    {
        var rootStmts = new List<IniStmtNode>();
        var stack = new Stack<FrameBuilder>();
        var inKeyOrConst = kind is IniSectionKind.Key or IniSectionKind.Preset or IniSectionKind.Constants;

        List<IniStmtNode> CurrentTarget() =>
            stack.Count > 0 ? stack.Peek().Branches[^1].Stmts : rootStmts;

        for (var idx = startIdx; idx < endIdx; idx++)
        {
            var lineNo = idx + 1;
            var raw = rawLines[idx];
            var trimmed = StripInlineComment(raw).Trim();
            if (string.IsNullOrEmpty(trimmed) || IsCommentLine(trimmed))
            {
                continue;
            }

            // Control-flow keywords (only inside executable sections, not [Key*] where `type = ...` / `$x = 0,1` live)
            if (!inKeyOrConst || kind == IniSectionKind.Constants)
            {
                if (TryMatchControlFlow(trimmed, out var cfKind, out var condRaw))
                {
                    if (cfKind == "if")
                    {
                        var condAst = ParseConditionWithDiag(condRaw!, sourcePath, lineNo, raw, diagnostics);
                        var fb = new FrameBuilder { StartLine = lineNo };
                        fb.Branches.Add((lineNo, condRaw, condAst, []));
                        stack.Push(fb);
                        continue;
                    }

                    if (cfKind == "elif")
                    {
                        var condAst = ParseConditionWithDiag(condRaw!, sourcePath, lineNo, raw, diagnostics);
                        if (stack.Count == 0)
                        {
                            // Wild dialect recovery: orphaned top-level `elif` (e.g. Eldreda Hot Maid v11 `elif $DecorHand == 0`)
                            diagnostics.Add(new IniParseDiagnostic(
                                sourcePath, lineNo, IniDiagnosticSeverity.Warning,
                                "AST_ORPHAN_ELIF_PROMOTED",
                                $"Section [{sectionName}] contains top-level '{cfKind}' without preceding 'if'; promoted to 'if'.",
                                raw));
                            var fb = new FrameBuilder { StartLine = lineNo, PromotedFromOrphanElif = true };
                            fb.Branches.Add((lineNo, condRaw, condAst, []));
                            stack.Push(fb);
                        }
                        else
                        {
                            stack.Peek().Branches.Add((lineNo, condRaw, condAst, []));
                        }
                        continue;
                    }

                    if (cfKind == "else")
                    {
                        if (stack.Count == 0)
                        {
                            diagnostics.Add(new IniParseDiagnostic(
                                sourcePath, lineNo, IniDiagnosticSeverity.Warning,
                                "AST_ORPHAN_ELSE_DROPPED",
                                $"Section [{sectionName}] contains unmatched top-level 'else'; ignored keyword.",
                                raw));
                        }
                        else
                        {
                            stack.Peek().Branches.Add((lineNo, null, null, []));
                        }
                        continue;
                    }

                    if (cfKind == "endif")
                    {
                        if (stack.Count == 0)
                        {
                            diagnostics.Add(new IniParseDiagnostic(
                                sourcePath, lineNo, IniDiagnosticSeverity.Warning,
                                "AST_EXTRA_ENDIF_DROPPED",
                                $"Section [{sectionName}] contains unmatched 'endif'; ignored.",
                                raw));
                        }
                        else
                        {
                            var closed = stack.Pop();
                            CurrentTarget().Add(BuildIfChainNode(closed, autoClosed: false));
                        }
                        continue;
                    }
                }
            }

            var stmt = ParseSingleStatement(trimmed, lineNo, sourcePath, diagnostics, inKeyOrConst);
            if (stmt is not null)
            {
                CurrentTarget().Add(stmt);
            }
        }

        while (stack.Count > 0)
        {
            var unclosed = stack.Pop();
            diagnostics.Add(new IniParseDiagnostic(
                sourcePath, unclosed.StartLine, IniDiagnosticSeverity.Warning,
                "AST_UNCLOSED_IF_AUTOCLOSED",
                $"Section [{sectionName}] has unclosed 'if' starting at line {unclosed.StartLine}; auto-closed at section end.",
                string.Empty));
            CurrentTarget().Add(BuildIfChainNode(unclosed, autoClosed: true));
        }

        return rootStmts;
    }

    private static IniIfChainStmt BuildIfChainNode(FrameBuilder fb, bool autoClosed)
    {
        var branches = fb.Branches
            .Select(b => new IniIfBranch(b.Line, b.CondRaw, b.CondAst, b.Stmts))
            .ToList();
        return new IniIfChainStmt(fb.StartLine, branches, fb.PromotedFromOrphanElif, autoClosed);
    }

    private static IniExprNode? ParseConditionWithDiag(
        string condRaw,
        string sourcePath,
        int lineNo,
        string rawLine,
        List<IniParseDiagnostic> diagnostics)
    {
        var ast = IniExprParser.TryParse(condRaw, out var err);
        if (ast is null)
        {
            diagnostics.Add(new IniParseDiagnostic(
                sourcePath, lineNo, IniDiagnosticSeverity.Warning,
                "AST_EXPR_FALLBACK",
                $"Condition expression kept as raw text ({err}): {condRaw}",
                rawLine));
        }
        return ast;
    }

    private static IniStmtNode? ParseSingleStatement(
        string trimmed,
        int lineNo,
        string sourcePath,
        List<IniParseDiagnostic> diagnostics,
        bool inKeyOrConstantsSection)
    {
        // 1. Variable declarations (`global persist $Body = 0`, `local $x = 1`, `global $active`)
        var vdMatch = VarDeclRegex.Match(trimmed);
        if (vdMatch.Success)
        {
            var mods = vdMatch.Groups["mods"].Value;
            var isGlobal = Regex.IsMatch(mods, @"\bglobal\b", RegexOptions.IgnoreCase);
            var isPersist = Regex.IsMatch(mods, @"\bpersist\b", RegexOptions.IgnoreCase);
            var isLocal = Regex.IsMatch(mods, @"\blocal\b", RegexOptions.IgnoreCase);
            var varName = vdMatch.Groups["var"].Value.Trim();
            var val = vdMatch.Groups["val"].Success ? vdMatch.Groups["val"].Value.Trim() : null;
            if (string.IsNullOrEmpty(val)) val = null;
            return new IniVarDeclStmt(lineNo, isGlobal, isPersist, isLocal, varName, val);
        }

        // 2. Run call (`run = CommandListFoo`, `post run = CustomShaderBar`)
        var runMatch = RunCmdRegex.Match(trimmed);
        if (runMatch.Success)
        {
            var phase = ParsePhase(runMatch.Groups["phase"].Value);
            return new IniRunStmt(lineNo, phase, runMatch.Groups["target"].Value.Trim());
        }

        // 3. Draw / Dispatch (`drawindexed = 1200, 0, 0`, `drawindexed = auto`, `dispatch = 64, 1, 1`, `Draw = 4, 0`)
        var drawMatch = DrawCmdRegex.Match(trimmed);
        if (drawMatch.Success)
        {
            var phase = ParsePhase(drawMatch.Groups["phase"].Value);
            var cmd = drawMatch.Groups["cmd"].Value;
            var argsRaw = drawMatch.Groups["args"].Value.Trim();

            if (cmd.Equals("drawindexed", StringComparison.OrdinalIgnoreCase))
            {
                if (argsRaw.Equals("auto", StringComparison.OrdinalIgnoreCase))
                {
                    return new IniDrawStmt(lineNo, phase, cmd, "auto", IsAuto: true);
                }

                var parts = argsRaw.Split(',').Select(p => p.Trim()).ToArray();
                if (parts.Length == 0 || string.IsNullOrEmpty(parts[0]) || (parts.Length >= 2 && string.IsNullOrEmpty(parts[1])))
                {
                    diagnostics.Add(new IniParseDiagnostic(
                        sourcePath, lineNo, IniDiagnosticSeverity.Warning,
                        "AST_MALFORMED_EMPTY_DRAW_DROPPED",
                        $"Dropped malformed incomplete drawindexed statement: '{trimmed}'",
                        trimmed));
                    return null;
                }

                if (parts.Length >= 2 && !string.IsNullOrEmpty(parts[0]) && !string.IsNullOrEmpty(parts[1]))
                {
                    var baseArg = parts.Length >= 3 ? parts[2] : "0";
                    return new IniDrawStmt(lineNo, phase, cmd, argsRaw, IsAuto: false, (parts[0], parts[1], baseArg));
                }
            }

            return new IniDrawStmt(lineNo, phase, cmd, argsRaw, IsAuto: argsRaw.Equals("auto", StringComparison.OrdinalIgnoreCase));
        }

        // 4. Clear (`clear = ResourceFoo 0 0 0 0`)
        var clearMatch = ClearCmdRegex.Match(trimmed);
        if (clearMatch.Success)
        {
            var phase = ParsePhase(clearMatch.Groups["phase"].Value);
            return new IniClearStmt(lineNo, phase, clearMatch.Groups["args"].Value.Trim());
        }

        // 5. General assignment (`lhs = rhs`, `post $active = 0`, `Resource\PB\Diffuse = ref ResourceFoo unless_null`)
        var eqIdx = FindTopLevelAssignmentEquals(trimmed);
        if (eqIdx > 0)
        {
            var rawLeft = trimmed[..eqIdx].Trim();
            var rawRight = trimmed[(eqIdx + 1)..].Trim();
            var phase = IniStmtPhase.Normal;

            if (rawLeft.StartsWith("pre ", StringComparison.OrdinalIgnoreCase) || rawLeft.StartsWith("pre\t", StringComparison.OrdinalIgnoreCase))
            {
                phase = IniStmtPhase.Pre;
                rawLeft = rawLeft[3..].Trim();
            }
            else if (rawLeft.StartsWith("post ", StringComparison.OrdinalIgnoreCase) || rawLeft.StartsWith("post\t", StringComparison.OrdinalIgnoreCase))
            {
                phase = IniStmtPhase.Post;
                rawLeft = rawLeft[4..].Trim();
            }

            ParseRightModifiers(rawRight, out var modifier, out var noViewCache, out var unlessNull, out var cleanTarget);
            return new IniAssignmentStmt(
                lineNo,
                phase,
                rawLeft,
                rawRight,
                modifier,
                noViewCache,
                unlessNull,
                cleanTarget);
        }

        // 6. Wild decorator / typo comment lines missing `;` (e.g. `Hands---`, stray `'`, or `:https://...` where author typed `:` instead of `;`)
        if (DecoratorLineRegex.IsMatch(trimmed)
            || trimmed == "'"
            || trimmed == "`"
            || trimmed.StartsWith(':'))
        {
            diagnostics.Add(new IniParseDiagnostic(
                sourcePath, lineNo, IniDiagnosticSeverity.Info,
                "AST_UNCOMMENTED_DECORATOR_SKIPPED",
                $"Skipped uncommented decorator/comment typo line: '{trimmed}'",
                trimmed));
            return null;
        }

        diagnostics.Add(new IniParseDiagnostic(
            sourcePath, lineNo, IniDiagnosticSeverity.Warning,
            "AST_UNKNOWN_STATEMENT",
            $"Unrecognized statement syntax: '{trimmed}'",
            trimmed));
        return new IniUnknownStmt(lineNo, trimmed);
    }

    private static int FindTopLevelAssignmentEquals(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '=') continue;
            // Ignore `==`, `!=`, `<=`, `>=`
            if (i + 1 < s.Length && s[i + 1] == '=')
            {
                i++;
                continue;
            }
            if (i > 0 && s[i - 1] is '!' or '<' or '>')
            {
                continue;
            }
            return i;
        }
        return -1;
    }

    private static void ParseRightModifiers(
        string rawRight,
        out IniBindModifier modifier,
        out bool noViewCache,
        out bool unlessNull,
        out string cleanTarget)
    {
        modifier = IniBindModifier.Direct;
        noViewCache = false;
        unlessNull = false;
        var work = rawRight.Trim();

        if (work.EndsWith(" unless_null", StringComparison.OrdinalIgnoreCase)
            || work.EndsWith("\tunless_null", StringComparison.OrdinalIgnoreCase))
        {
            unlessNull = true;
            work = work[..^"unless_null".Length].TrimEnd();
        }

        while (true)
        {
            if (TryStripPrefixKeyword(ref work, "ref"))
            {
                modifier = IniBindModifier.Ref;
                continue;
            }
            if (TryStripPrefixKeyword(ref work, "copy_desc") || TryStripPrefixKeyword(ref work, "copy_description"))
            {
                modifier = IniBindModifier.CopyDesc;
                continue;
            }
            if (TryStripPrefixKeyword(ref work, "copy"))
            {
                modifier = IniBindModifier.Copy;
                continue;
            }
            if (TryStripPrefixKeyword(ref work, "set_viewport"))
            {
                modifier = IniBindModifier.SetViewport;
                continue;
            }
            if (TryStripPrefixKeyword(ref work, "no_view_cache"))
            {
                noViewCache = true;
                continue;
            }
            break;
        }

        cleanTarget = work;
    }

    private static bool TryStripPrefixKeyword(ref string s, string kw)
    {
        if (s.Length > kw.Length
            && s.StartsWith(kw, StringComparison.OrdinalIgnoreCase)
            && char.IsWhiteSpace(s[kw.Length]))
        {
            s = s[kw.Length..].TrimStart();
            return true;
        }
        return false;
    }

    private static IniStmtPhase ParsePhase(string raw)
    {
        if (raw.Equals("pre", StringComparison.OrdinalIgnoreCase)) return IniStmtPhase.Pre;
        if (raw.Equals("post", StringComparison.OrdinalIgnoreCase)) return IniStmtPhase.Post;
        return IniStmtPhase.Normal;
    }

    private static bool TryMatchControlFlow(string trimmed, out string kind, out string? condition)
    {
        kind = string.Empty;
        condition = null;

        if (trimmed.Equals("else", StringComparison.OrdinalIgnoreCase))
        {
            kind = "else";
            return true;
        }

        if (trimmed.Equals("endif", StringComparison.OrdinalIgnoreCase))
        {
            kind = "endif";
            return true;
        }

        if (trimmed.StartsWith("else if", StringComparison.OrdinalIgnoreCase)
            && (trimmed.Length == 7 || char.IsWhiteSpace(trimmed[7]) || trimmed[7] == '('))
        {
            kind = "elif";
            condition = trimmed[7..].Trim();
            return !string.IsNullOrEmpty(condition);
        }

        if (trimmed.StartsWith("elif", StringComparison.OrdinalIgnoreCase)
            && (trimmed.Length > 4 && (char.IsWhiteSpace(trimmed[4]) || trimmed[4] == '(')))
        {
            kind = "elif";
            condition = trimmed[4..].Trim();
            return !string.IsNullOrEmpty(condition);
        }

        if (trimmed.StartsWith("if", StringComparison.OrdinalIgnoreCase)
            && (trimmed.Length > 2 && (char.IsWhiteSpace(trimmed[2]) || trimmed[2] == '(')))
        {
            kind = "if";
            condition = trimmed[2..].Trim();
            return !string.IsNullOrEmpty(condition);
        }

        return false;
    }

    private static bool IsCommentLine(string trimmed) =>
        trimmed.StartsWith(';') || trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('#');

    private static string StripInlineComment(string rawLine)
    {
        if (string.IsNullOrEmpty(rawLine)) return string.Empty;
        var firstNonWs = 0;
        while (firstNonWs < rawLine.Length && char.IsWhiteSpace(rawLine[firstNonWs])) firstNonWs++;
        if (firstNonWs >= rawLine.Length) return string.Empty;
        if (rawLine[firstNonWs] == ';'
            || rawLine[firstNonWs] == '#'
            || (firstNonWs + 1 < rawLine.Length && rawLine[firstNonWs] == '/' && rawLine[firstNonWs + 1] == '/'))
        {
            return string.Empty;
        }

        var inQuotes = false;
        for (var i = firstNonWs; i < rawLine.Length; i++)
        {
            var c = rawLine[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (!inQuotes && c == ';')
            {
                // Preserve `;` keybind assignment like `key = ;` or `back = ;`!
                var before = rawLine[..i].Trim();
                if (Regex.IsMatch(before, @"^(?:key|back|xb_[a-z_]+)\s*=\s*(?:(?:no_)?(?:ctrl|alt|shift|modifiers)\s+)*$", RegexOptions.IgnoreCase))
                {
                    continue;
                }
                return rawLine[..i];
            }
        }
        return rawLine;
    }

    private static bool IsSlashCommentedSectionHeader(string rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine)) return false;
        var t = rawLine.TrimStart();
        if (!t.StartsWith("//", StringComparison.Ordinal)) return false;
        var afterSlashes = t.TrimStart('/').TrimStart();
        return IsSectionHeader(afterSlashes, out _);
    }

    private static bool IsSectionHeader(string trimmed, out string sectionName)
    {
        sectionName = string.Empty;
        if (trimmed.Length < 3 || trimmed[0] != '[') return false;
        var closeIdx = trimmed.IndexOf(']');
        if (closeIdx < 0)
        {
            // Tolerate author typos where a valid 3DMigoto section header misses its closing `]` (e.g. `[Resource-t9`).
            var unclosed = trimmed[1..].Trim();
            if (unclosed.Length > 0
                && !unclosed.Contains('=')
                && !unclosed.Contains(';')
                && LooksLikeReal3dMigotoSectionName(unclosed))
            {
                sectionName = unclosed;
                return true;
            }
            return false;
        }
        if (closeIdx <= 1) return false;
        var tail = trimmed[(closeIdx + 1)..].Trim();
        if (tail.Length > 0 && !tail.StartsWith(';') && !tail.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }
        sectionName = trimmed[1..closeIdx].Trim();
        return sectionName.Length > 0;
    }

    private static bool LooksLikeReal3dMigotoSectionName(string name)
    {
        string[] prefixes =
        [
            "Constants", "Present", "Key", "Preset", "TextureOverride", "ShaderOverride",
            "ShaderRegex", "CustomShader", "CommandList", "Resource", "Include",
            "Logging", "System", "Device", "Rendering", "Hunting", "Loader", "Profile"
        ];
        return prefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsRawRegexPayloadSection(IniSectionKind kind) =>
        kind is IniSectionKind.ShaderRegexPattern
            or IniSectionKind.ShaderRegexInsertDeclarations
            or IniSectionKind.ShaderRegexReplace;

    private static bool IsRawPayloadSection(
        string sectionName,
        IniSectionKind kind,
        string[] lines,
        int startIdx,
        int count)
    {
        if (IsRawRegexPayloadSection(kind)) return true;

        // Inline ASCII text/data Resource sections (e.g. `[ResourceCreditText]` with `type = Buffer` / `data = ...` or raw text lines)
        if (kind == IniSectionKind.Resource)
        {
            for (var k = 0; k < count; k++)
            {
                var t = lines[startIdx + k].Trim();
                if (t.StartsWith("format", StringComparison.OrdinalIgnoreCase)
                    && t.Contains("R8_UINT", StringComparison.OrdinalIgnoreCase))
                {
                    // Could still be key-value if all lines have `=`, check if any non-comment line lacks `=`
                    for (var m = 0; m < count; m++)
                    {
                        var ml = lines[startIdx + m].Trim();
                        if (string.IsNullOrEmpty(ml) || IsCommentLine(ml)) continue;
                        if (!ml.Contains('=')) return true;
                    }
                }
            }
        }

        return false;
    }

    public static IniSectionKind ClassifySectionKind(string name)
    {
        if (name.Equals("Constants", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.Constants;
        if (name.Equals("Present", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.Present;
        if (name.Equals("Logging", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.Logging;
        if (name.Equals("System", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.System;
        if (name.Equals("Device", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.Device;
        if (name.Equals("Rendering", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.Rendering;
        if (name.Equals("Hunting", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.Hunting;
        if (name.Equals("Loader", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.Loader;
        if (name.StartsWith("Include", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.Include;
        if (name.StartsWith("Key", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.Key;
        if (name.StartsWith("Preset", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.Preset;
        if (name.StartsWith("TextureOverride", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.TextureOverride;
        if (name.StartsWith("ShaderOverride", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.ShaderOverride;
        if (name.StartsWith("ShaderRegex", StringComparison.OrdinalIgnoreCase))
        {
            if (name.EndsWith(".Pattern", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.ShaderRegexPattern;
            if (name.EndsWith(".InsertDeclarations", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.ShaderRegexInsertDeclarations;
            if (name.EndsWith(".Replace", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.ShaderRegexReplace;
            return IniSectionKind.ShaderRegex;
        }
        if (name.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.CustomShader;
        if (name.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.CommandList;
        if (name.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)) return IniSectionKind.Resource;
        return IniSectionKind.Unknown;
    }
}
