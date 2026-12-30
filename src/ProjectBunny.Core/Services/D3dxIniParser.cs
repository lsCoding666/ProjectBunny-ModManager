using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public static partial class D3dxIniParser
{
    private static readonly Regex SectionRegex = new(
        @"^[ \t]*(?:\uFEFF)?\[([^\]\r\n]+)\][ \t]*(?=\r?$)",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex IncludeLineRegex = new(
        @"^[ \t]*include[ \t]*=[ \t]*(?:""([^""\r\n]+)""|([^;\r\n]+?))[ \t]*(?:;[^\r\n]*)?(?:\r?\n|$)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Dx12MarkerRegex = new(
        @"^[ \t]*(?:;[ \t]*(?:Auto-converted to )?Project Bunny DX12\b|shader_model[ \t]*=[ \t]*[a-z]+_6_\d|cs_hash[ \t]*=|match_cs_t\d+_hash[ \t]*=|cs_preskin_command_list[ \t]*=|cs_palette_srv_slot[ \t]*=|compute_scope[ \t]*=|compute_full_write[ \t]*=)|\bps_srv_format\(",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex V3PreSkinMarkerRegex = new(
        @"^[ \t]*(?:cs_preskin_command_list|cs_palette_srv_slot)[ \t]*=",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NativePaletteGateRegex = new(
        @"^[ \t]*descriptor_native_palette_views[ \t]*=[ \t]*1(?:[ \t]*(?:;.*)?)?\r?$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReserveDirectDrawSlotsRegex = new(
        @"^[ \t]*reserve_direct_draw_slots[ \t]*=[ \t]*1(?:[ \t]*(?:;.*)?)?\r?$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HuntingEnabledRegex = new(
        @"^[ \t]*hunting[ \t]*=[ \t]*[12](?:[ \t]*(?:;.*)?)?\r?$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FileRefRegex = new(
        @"^[ \t]*(include(?:_recursive)?|filename|[vphdgcs]s|ps_epilogue)[ \t]*=[ \t]*([^;\r\n]+)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex OverrideSectionRegex = new(
        @"^\[[ \t]*(TextureOverride[^\]\r\n]*)\][ \t]*\r?\n(.*?)(?=^\[|\z)",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TargetHashRegex = new(
        @"^[ \t]*(?:hash|match_cs_t0_hash)[ \t]*=[ \t]*([0-9a-f]{8,16})\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KeySectionRegex = new(
        @"^\[[ \t]*(Key[^\]\r\n]*)\][ \t]*\r?\n(.*?)(?=^\[|\z)",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KeyLineRegex = new(
        @"^[ \t]*key[ \t]*=[ \t]*((?:(?:no_)?(?:ctrl|control|alt|shift|lwin|rwin|modifiers)[ \t]+)*;|[^;\r\n]+)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TypeLineRegex = new(
        @"^[ \t]*type[ \t]*=[ \t]*([^;\r\n]+)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VarAssignRegex = new(
        @"^[ \t]*(\$[A-Za-z0-9_]+)[ \t]*=[ \t]*([^;\r\n]+)",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Dictionary<string, string> FriendlyVarNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dress"] = "裙装",
        ["heel"] = "高跟鞋",
        ["heels"] = "高跟鞋",
        ["shoes"] = "鞋子",
        ["hair"] = "发型",
        ["hairac"] = "发饰",
        ["haircolor"] = "发色",
        ["haircl"] = "发色",
        ["hairgloss"] = "发丝光泽",
        ["mask"] = "面具",
        ["stocking"] = "丝袜",
        ["stockinggloss"] = "丝袜光泽",
        ["socks"] = "袜子",
        ["sockcl"] = "袜子配色",
        ["gloss"] = "材质光泽",
        ["skincolor"] = "肤色",
        ["color"] = "配色",
        ["suitcl"] = "服装配色",
        ["clothing"] = "服装",
        ["fullsuit"] = "套装",
        ["top"] = "上衣",
        ["topac"] = "上衣配饰",
        ["skirt"] = "裙摆",
        ["skirthem1"] = "裙边1",
        ["skirthem2"] = "裙边2",
        ["glove"] = "手套",
        ["glovegloss"] = "手套光泽",
        ["sleeves"] = "袖子",
        ["cloak"] = "披风",
        ["cloakcolor"] = "披风配色",
        ["leotard"] = "紧身衣",
        ["makeup"] = "妆容",
        ["eyes"] = "眼部",
        ["clickedslot"] = "面板点击切换",
        ["hold"] = "面板拖动",
        ["holdshape"] = "滑块拖动",
        ["mouse_clicked"] = "鼠标点击",
        ["click"] = "点击",
        ["tiara"] = "头冠",
        ["earrings"] = "耳环",
        ["choker"] = "项圈",
        ["bra"] = "内衣",
        ["underwear"] = "下装内衣",
        ["wings"] = "翅膀",
        ["wingscl"] = "翅膀配色",
        ["bigwings"] = "大翅膀",
        ["rings"] = "戒指",
        ["extraac"] = "额外配饰",
        ["legring"] = "腿环",
        ["bangle"] = "手镯",
        ["armac"] = "臂饰",
        ["tattoo"] = "纹身",
        ["menu"] = "Mod 内置菜单",
        ["jacket"] = "外套",
        ["coat"] = "外套",
        ["hat"] = "帽子",
        ["glasses"] = "眼镜",
        ["weapon"] = "武器",
        ["tail"] = "尾巴"
    };

    private static readonly Regex InvalidPathCharsRegex = new(
        @"[\x00-\x1f<>:""|?*]",
        RegexOptions.Compiled);

    private static readonly Regex ReservedDeviceNameRegex = new(
        @"^(?:CON|PRN|AUX|NUL|(?:COM|LPT)[1-9\u00B9\u00B2\u00B3])$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string NormalizeIncludeKey(string value)
    {
        var normalized = value.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }
        return normalized.ToLowerInvariant();
    }

    public static string ToWindowsIncludePath(string value)
    {
        var cleaned = value.Trim().Replace('/', '\\');
        while (cleaned.StartsWith(@".\", StringComparison.Ordinal))
        {
            cleaned = cleaned[2..];
        }
        return cleaned;
    }

    public static string ValidateMemberPath(string rawPath)
    {
        var normalized = rawPath.Replace('\\', '/').TrimEnd('/');
        var parts = normalized.Split('/');
        if (parts.Length == 0)
        {
            throw new ArgumentException($"ZIP 内的路径不安全或无法在 Windows 使用：{rawPath}");
        }

        foreach (var part in parts)
        {
            var dotIdx = part.IndexOf('.');
            var stem = dotIdx >= 0 ? part[..dotIdx] : part;
            if (string.IsNullOrEmpty(part)
                || part is "." or ".."
                || part.EndsWith(' ')
                || part.EndsWith('.')
                || InvalidPathCharsRegex.IsMatch(part)
                || ReservedDeviceNameRegex.IsMatch(stem))
            {
                throw new ArgumentException($"ZIP 内的路径不安全或无法在 Windows 使用：{rawPath}");
            }
        }

        return string.Join('/', parts);
    }

    public static (int Start, int End, List<Match> Matches)? FindIncludeSection(string text)
    {
        var headers = SectionRegex.Matches(text);
        for (var i = 0; i < headers.Count; i++)
        {
            if (headers[i].Groups[1].Value.Trim().Equals("include", StringComparison.OrdinalIgnoreCase))
            {
                var start = headers[i].Index + headers[i].Length;
                var end = i + 1 < headers.Count ? headers[i + 1].Index : text.Length;
                var block = text[start..end];
                var matches = IncludeLineRegex.Matches(block).Cast<Match>().ToList();
                return (start, end, matches);
            }
        }
        return null;
    }

    public static List<string> GetRawIncludePaths(string iniText)
    {
        var section = FindIncludeSection(iniText);
        if (section is null)
        {
            return [];
        }

        return section.Value.Matches
            .Select(m => (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim())
            .Where(s => !string.IsNullOrEmpty(s))
            .ToList();
    }

    public static HashSet<string> GetActiveIncludeKeys(string iniText)
    {
        return GetRawIncludePaths(iniText)
            .Select(NormalizeIncludeKey)
            .ToHashSet(StringComparer.Ordinal);
    }

    public static bool HasForwardSlashIncludes(string iniText)
    {
        return GetRawIncludePaths(iniText).Any(p => p.Contains('/'));
    }

    public static string ResolveIncludePath(string gameDirectory, string includePath)
    {
        var trimmed = (includePath ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.IsNullOrWhiteSpace(gameDirectory) ? string.Empty : Path.GetFullPath(gameDirectory);
        }

        var normalized = trimmed.Replace('/', Path.DirectorySeparatorChar);
        return Path.IsPathRooted(normalized)
            ? Path.GetFullPath(normalized)
            : Path.GetFullPath(Path.Combine(gameDirectory, normalized));
    }

    /// <summary>
    /// Matches DX12 runtime MigotoIniLoaderPath::MakeRelativeNamespace (PathRelativePathToW
    /// on the same drive root, falling back to full path across drives).
    /// </summary>
    public static string ResolveUserConfigNamespace(string gameDirectory, string includePath)
    {
        var fullGame = Path.GetFullPath(gameDirectory);
        var fullTarget = ResolveIncludePath(fullGame, includePath);
        if (string.IsNullOrEmpty(fullTarget))
        {
            return ToWindowsIncludePath(includePath);
        }

        var gameRoot = Path.GetPathRoot(fullGame);
        var targetRoot = Path.GetPathRoot(fullTarget);
        if (!string.IsNullOrEmpty(gameRoot)
            && string.Equals(gameRoot, targetRoot, StringComparison.OrdinalIgnoreCase))
        {
            return ToWindowsIncludePath(Path.GetRelativePath(fullGame, fullTarget));
        }

        return ToWindowsIncludePath(fullTarget);
    }

    private static bool TryResolveIncludeFullPath(string gameDirectory, string rawInclude, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(gameDirectory) || string.IsNullOrWhiteSpace(rawInclude))
        {
            return false;
        }

        var trimmed = rawInclude.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed)
            || trimmed.IndexOfAny(['$', '%', '<', '>', '*', '?']) >= 0)
        {
            return false;
        }

        try
        {
            var normalized = trimmed.Replace('/', Path.DirectorySeparatorChar);
            fullPath = Path.GetFullPath(
                Path.IsPathRooted(normalized)
                    ? normalized
                    : Path.Combine(gameDirectory, normalized));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static List<string> FindMissingIncludes(
        string iniText,
        string gameDirectory,
        Func<string, bool>? isProtectedInclude = null)
    {
        var missing = new List<string>();
        foreach (var raw in GetRawIncludePaths(iniText))
        {
            if (isProtectedInclude?.Invoke(raw) == true)
            {
                continue;
            }

            if (TryResolveIncludeFullPath(gameDirectory, raw, out var fullPath) && !File.Exists(fullPath))
            {
                missing.Add(raw);
            }
        }

        return missing;
    }

    public static (string UpdatedText, List<string> RemovedPaths) RemoveMissingIncludes(
        string iniText,
        string gameDirectory,
        Func<string, bool>? isProtectedInclude = null)
    {
        var missing = FindMissingIncludes(iniText, gameDirectory, isProtectedInclude);
        if (missing.Count == 0)
        {
            return (iniText, missing);
        }

        var missingKeys = missing.Select(NormalizeIncludeKey).ToHashSet(StringComparer.Ordinal);
        var normalizedText = NormalizeIncludeSlashes(iniText);
        var section = FindIncludeSection(normalizedText);
        if (section is null)
        {
            return (iniText, []);
        }

        var (start, end, _) = section.Value;
        var block = normalizedText[start..end];
        var updatedBlock = IncludeLineRegex.Replace(block, match =>
        {
            var raw = (match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value).Trim();
            if (isProtectedInclude?.Invoke(raw) == true)
            {
                return match.Value;
            }

            return missingKeys.Contains(NormalizeIncludeKey(raw)) ? string.Empty : match.Value;
        });

        var updatedText = string.Concat(normalizedText.AsSpan(0, start), updatedBlock, normalizedText.AsSpan(end));
        return (updatedText, missing);
    }

    public static string NormalizeIncludeSlashes(string iniText)
    {
        var section = FindIncludeSection(iniText);
        if (section is null)
        {
            return iniText;
        }

        var (start, end, _) = section.Value;
        var block = iniText[start..end];
        var fixedBlock = IncludeLineRegex.Replace(block, match =>
        {
            var group = match.Groups[1].Success ? match.Groups[1] : match.Groups[2];
            var raw = group.Value.Trim();
            var fixedPath = ToWindowsIncludePath(raw);
            if (string.Equals(raw, fixedPath, StringComparison.Ordinal))
            {
                return match.Value;
            }
            var relIndex = group.Index - match.Index;
            return string.Concat(
                match.Value.AsSpan(0, relIndex),
                fixedPath,
                match.Value.AsSpan(relIndex + group.Length));
        });

        return string.Concat(iniText.AsSpan(0, start), fixedBlock, iniText.AsSpan(end));
    }

    public static string ChangeInclude(string iniText, string includePath, bool enabled)
    {
        iniText = NormalizeIncludeSlashes(iniText);
        var section = FindIncludeSection(iniText);
        var newLine = iniText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        if (section is null)
        {
            if (!enabled)
            {
                return iniText;
            }
            iniText = iniText.TrimEnd('\r', '\n') + newLine + newLine + "[Include]" + newLine;
            section = FindIncludeSection(iniText);
        }

        var (start, end, _) = section!.Value;
        var block = iniText[start..end];
        var key = NormalizeIncludeKey(includePath);
        var winPath = ToWindowsIncludePath(includePath);

        if (enabled)
        {
            if (GetActiveIncludeKeys(iniText).Contains(key))
            {
                return iniText;
            }
            var line = "include = " + winPath;
            var body = string.IsNullOrEmpty(block) ? newLine : block;
            if (!body.StartsWith("\r\n", StringComparison.Ordinal) && !body.StartsWith('\n'))
            {
                body = newLine + body;
            }
            block = newLine + line + body;
        }
        else
        {
            block = IncludeLineRegex.Replace(block, match =>
            {
                var raw = (match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value).Trim();
                return NormalizeIncludeKey(raw) == key ? string.Empty : match.Value;
            });
        }

        return string.Concat(iniText.AsSpan(0, start), block, iniText.AsSpan(end));
    }

    public static byte[] ChangeIncludeBytes(byte[] iniBytes, string includePath, bool enabled)
    {
        var hasBom = iniBytes.Length >= 3 && iniBytes[0] == 0xEF && iniBytes[1] == 0xBB && iniBytes[2] == 0xBF;
        var text = Utf8NoBom.GetString(hasBom ? iniBytes.AsSpan(3) : iniBytes);
        var updated = ChangeInclude(text, includePath, enabled);
        var bodyBytes = Utf8NoBom.GetBytes(updated);
        if (!hasBom)
        {
            return bodyBytes;
        }
        var result = new byte[3 + bodyBytes.Length];
        result[0] = 0xEF;
        result[1] = 0xBB;
        result[2] = 0xBF;
        Buffer.BlockCopy(bodyBytes, 0, result, 3, bodyBytes.Length);
        return result;
    }

    public static IReadOnlyList<ProjectBunny.Core.Models.ModHotkeyInfo> ExtractHotkeys(string iniText)
    {
        var result = new List<ProjectBunny.Core.Models.ModHotkeyInfo>();
        foreach (Match section in KeySectionRegex.Matches(iniText))
        {
            var sectionName = section.Groups[1].Value.Trim();
            var body = section.Groups[2].Value;
            var keyMatch = KeyLineRegex.Match(body);
            if (!keyMatch.Success) continue;

            var rawKey = keyMatch.Groups[1].Value.Trim();
            var formattedKey = FormatKeyBinding(rawKey);
            if (string.IsNullOrWhiteSpace(formattedKey)) continue;

            var typeStr = TypeLineRegex.Match(body) is { Success: true } tm ? tm.Groups[1].Value.Trim().ToLowerInvariant() : "cycle";
            var varMatch = VarAssignRegex.Match(body);
            var rawVar = varMatch.Success ? varMatch.Groups[1].Value.Trim() : string.Empty;
            var rawValues = varMatch.Success ? varMatch.Groups[2].Value.Trim() : string.Empty;

            var stateList = rawValues
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            var cleanVar = rawVar.TrimStart('$');
            var fallbackName = Regex.Replace(sectionName, @"^Key(?:Swap_?)?\$?", "", RegexOptions.IgnoreCase).Trim('_');
            var keyName = !string.IsNullOrWhiteSpace(cleanVar) ? cleanVar : (!string.IsNullOrWhiteSpace(fallbackName) ? fallbackName : sectionName);

            var label = FriendlyVarNames.TryGetValue(keyName, out var cn)
                ? $"{cn} ({keyName})"
                : keyName;

            var stateSummary = typeStr == "hold"
                ? "按住生效"
                : stateList.Count switch
                {
                    <= 1 => "触发",
                    2 => "开关",
                    _ => $"{stateList.Count} 档循环"
                };

            result.Add(new ProjectBunny.Core.Models.ModHotkeyInfo(
                sectionName,
                formattedKey,
                label,
                rawVar,
                stateList.Count,
                stateSummary));
        }

        return result;
    }

    public static string FormatKeyBinding(string rawKey)
    {
        var tokens = rawKey.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var modifiers = new List<string>();
        var keys = new List<string>();

        foreach (var token in tokens)
        {
            var upper = token.ToUpperInvariant();
            if (upper.StartsWith("NO_", StringComparison.Ordinal))
            {
                continue; // skip no_ctrl / no_modifiers / no_shift / no_alt
            }

            switch (upper)
            {
                case "CTRL" or "CONTROL" or "VK_CONTROL" or "VK_LCONTROL" or "VK_RCONTROL":
                    if (!modifiers.Contains("Ctrl")) modifiers.Add("Ctrl");
                    break;
                case "ALT" or "VK_MENU" or "VK_LMENU" or "VK_RMENU":
                    if (!modifiers.Contains("Alt")) modifiers.Add("Alt");
                    break;
                case "SHIFT" or "VK_SHIFT" or "VK_LSHIFT" or "VK_RSHIFT":
                    if (!modifiers.Contains("Shift")) modifiers.Add("Shift");
                    break;
                default:
                    keys.Add(MapKeyToken(token));
                    break;
            }
        }

        return string.Join(" + ", modifiers.Concat(keys));
    }

    private static string MapKeyToken(string token)
    {
        return token.ToUpperInvariant() switch
        {
            "UP" or "VK_UP" => "↑",
            "DOWN" or "VK_DOWN" => "↓",
            "LEFT" or "VK_LEFT" => "←",
            "RIGHT" or "VK_RIGHT" => "→",
            "LBUTTON" or "VK_LBUTTON" => "鼠标左键",
            "RBUTTON" or "VK_RBUTTON" => "鼠标右键",
            "MBUTTON" or "VK_MBUTTON" => "鼠标中键",
            "XBUTTON1" or "VK_XBUTTON1" => "鼠标侧键1",
            "XBUTTON2" or "VK_XBUTTON2" => "鼠标侧键2",
            "SPACE" or "VK_SPACE" => "Space",
            "RETURN" or "ENTER" or "VK_RETURN" => "Enter",
            "TAB" or "VK_TAB" => "Tab",
            "BACK" or "BACKSPACE" or "VK_BACK" => "Backspace",
            "OEM_1" => ";",
            "OEM_2" => "/",
            "OEM_4" => "[",
            "OEM_6" => "]",
            "OEM_7" => "'",
            "OEM_COMMA" => ",",
            "OEM_PERIOD" => ".",
            var s when s.StartsWith("VK_", StringComparison.Ordinal) => s[3..],
            var s when s.Length == 1 => s.ToUpperInvariant(),
            _ => token
        };
    }

    private static readonly Regex MutatingOverrideDirectiveRegex = new(
        @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?(?:this|ib|vb\d+|(?:ps|vs|cs|gs|hs|ds)-[tu]\d+|(?:ps|vs|cs)-cb\d+|Resource\\[^\s=]+|handling|run|draw[a-z]*|checktextureoverride|cs_preskin_[a-z_]+|override_[a-z_]+)[ \t]*=",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public sealed record OverrideTargetDescriptor(
        string SectionName,
        string Hash,
        bool IsPreSkin,
        string? CsHash,
        string? MatchCsT0Hash,
        string? MatchCsT1Hash,
        int? MatchFirstIndex,
        int? MatchIndexCount,
        bool IsSkinGuardedPureTex);

    private static readonly Regex SectionCsHashRegex = new(
        @"^[ \t]*cs_hash[ \t]*=[ \t]*([0-9a-fA-F]{8,16})\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SectionMatchCsT0Regex = new(
        @"^[ \t]*match_cs_t0_hash[ \t]*=[ \t]*([0-9a-fA-F]{8,16})\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SectionMatchCsT1Regex = new(
        @"^[ \t]*match_cs_t1_hash[ \t]*=[ \t]*([0-9a-fA-F]{8,16})\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SectionMatchFirstIndexRegex = new(
        @"^[ \t]*match_first_index[ \t]*=[ \t]*(\d+)\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SectionMatchIndexCountRegex = new(
        @"^[ \t]*match_index_count[ \t]*=[ \t]*(\d+)\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SectionPreSkinMarkerRegex = new(
        @"^[ \t]*cs_preskin_[a-z_]+[ \t]*=",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SectionIbBindingRegex = new(
        @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?ib[ \t]*=",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SkinActiveGuardIfRegex = new(
        @"^[ \t]*if[ \t]+\$pb_skin_active[ \t]*(?:==[ \t]*1|>[ \t]*0)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HandlingSkipDirectiveRegex = new(
        @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?handling[ \t]*=[ \t]*skip\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static HashSet<string> ExtractOverrideTargets(string iniText, bool excludePassiveVariableProbes = false)
    {
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match section in OverrideSectionRegex.Matches(iniText))
        {
            if (section.Groups[1].Value.Trim().EndsWith("_UncoveredSkip", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var body = section.Groups[2].Value;
            if (excludePassiveVariableProbes && !MutatingOverrideDirectiveRegex.IsMatch(body))
            {
                continue;
            }

            foreach (Match hashMatch in TargetHashRegex.Matches(body))
            {
                var hash = hashMatch.Groups[1].Value.ToLowerInvariant();
                if (hash != "deadbeef")
                {
                    targets.Add(hash);
                }
            }
        }
        return targets;
    }

    public static IReadOnlyList<OverrideTargetDescriptor> ExtractOverrideTargetDescriptors(
        string iniText,
        bool excludePassiveVariableProbes = false)
    {
        var list = new List<OverrideTargetDescriptor>();
        foreach (Match section in OverrideSectionRegex.Matches(iniText))
        {
            var secName = section.Groups[1].Value.Trim();
            if (secName.EndsWith("_UncoveredSkip", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var body = section.Groups[2].Value;
            if (excludePassiveVariableProbes && !MutatingOverrideDirectiveRegex.IsMatch(body))
            {
                continue;
            }

            var hashMatches = TargetHashRegex.Matches(body);
            if (hashMatches.Count == 0)
            {
                continue;
            }

            var csHash = SectionCsHashRegex.Match(body) is { Success: true } csm ? csm.Groups[1].Value.ToLowerInvariant() : null;
            var matchCsT0 = SectionMatchCsT0Regex.Match(body) is { Success: true } t0m ? t0m.Groups[1].Value.ToLowerInvariant() : null;
            var matchCsT1 = SectionMatchCsT1Regex.Match(body) is { Success: true } t1m ? t1m.Groups[1].Value.ToLowerInvariant() : null;
            int? matchFirst = SectionMatchFirstIndexRegex.Match(body) is { Success: true } fm && int.TryParse(fm.Groups[1].Value, out var fVal) ? fVal : null;
            int? matchCount = SectionMatchIndexCountRegex.Match(body) is { Success: true } cm && int.TryParse(cm.Groups[1].Value, out var cVal) ? cVal : null;
            var isPreSkin = SectionPreSkinMarkerRegex.IsMatch(body)
                || !string.IsNullOrEmpty(matchCsT0)
                || secName.Contains("_PreSkin_", StringComparison.OrdinalIgnoreCase);

            var isSkinGuardedPureTex = !isPreSkin
                && !SectionIbBindingRegex.IsMatch(body)
                && IsBodyGuardedBySkinActive(body);

            foreach (Match hashMatch in hashMatches)
            {
                var hash = hashMatch.Groups[1].Value.ToLowerInvariant();
                if (hash == "deadbeef")
                {
                    continue;
                }

                list.Add(new OverrideTargetDescriptor(
                    secName,
                    hash,
                    isPreSkin,
                    csHash,
                    matchCsT0,
                    matchCsT1,
                    matchFirst,
                    matchCount,
                    isSkinGuardedPureTex));
            }
        }

        return list;
    }

    public static bool OverrideTargetsConflict(
        OverrideTargetDescriptor a,
        OverrideTargetDescriptor b,
        bool allowDistinctSkinGuardedPureTex = false)
    {
        if (!string.Equals(a.Hash, b.Hash, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (a.IsPreSkin != b.IsPreSkin)
        {
            return false;
        }

        if (a.IsPreSkin)
        {
            if (!string.IsNullOrEmpty(a.MatchCsT0Hash) && !string.IsNullOrEmpty(b.MatchCsT0Hash)
                && !string.Equals(a.MatchCsT0Hash, b.MatchCsT0Hash, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (!string.IsNullOrEmpty(a.MatchCsT1Hash) && !string.IsNullOrEmpty(b.MatchCsT1Hash)
                && !string.Equals(a.MatchCsT1Hash, b.MatchCsT1Hash, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (!string.IsNullOrEmpty(a.CsHash) && !string.IsNullOrEmpty(b.CsHash)
                && !string.Equals(a.CsHash, b.CsHash, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return true;
        }

        // Draw/TextureOverride: exact predicate discrimination on `match_first_index` and `match_index_count`.
        // Two draws with different `match_first_index` or different `match_index_count` are mutually exclusive
        // (e.g. Lucy Part4 2148+270 vs Pulchra Part4 2358+60 sharing an accessory IB hash).
        if (a.MatchFirstIndex.HasValue && b.MatchFirstIndex.HasValue
            && a.MatchFirstIndex.Value != b.MatchFirstIndex.Value)
        {
            return false;
        }

        if (a.MatchIndexCount.HasValue && b.MatchIndexCount.HasValue
            && a.MatchIndexCount.Value != b.MatchIndexCount.Value)
        {
            return false;
        }

        if (allowDistinctSkinGuardedPureTex && a.IsSkinGuardedPureTex && b.IsSkinGuardedPureTex)
        {
            return false;
        }

        return true;
    }

    public static bool HasConflictingOverrideTargets(
        IReadOnlyList<OverrideTargetDescriptor> targetDescriptors,
        IReadOnlyList<OverrideTargetDescriptor> otherDescriptors,
        bool allowDistinctSkinGuardedPureTex = false)
    {
        if (targetDescriptors.Count == 0 || otherDescriptors.Count == 0)
        {
            return false;
        }

        foreach (var a in targetDescriptors)
        {
            foreach (var b in otherDescriptors)
            {
                if (OverrideTargetsConflict(a, b, allowDistinctSkinGuardedPureTex))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsBodyGuardedBySkinActive(string body)
    {
        var depth = 0;
        var hasSkinActiveGuard = false;

        foreach (var rawLine in body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var semi = rawLine.IndexOf(';');
            var line = (semi >= 0 ? rawLine[..semi] : rawLine).Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("if ", StringComparison.OrdinalIgnoreCase) || line.StartsWith("if\t", StringComparison.OrdinalIgnoreCase))
            {
                if (depth == 0 && SkinActiveGuardIfRegex.IsMatch(line))
                {
                    hasSkinActiveGuard = true;
                }
                depth++;
                continue;
            }

            if (line.Equals("endif", StringComparison.OrdinalIgnoreCase))
            {
                if (depth > 0) depth--;
                continue;
            }

            if (line.StartsWith("elif ", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("elif\t", StringComparison.OrdinalIgnoreCase)
                || line.Equals("else", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Any top-level mutating directive (handling = skip, drawindexed, run =, Resource\PB\*, ps-t*)
            // outside the `$pb_skin_active` guard disqualifies safe multi-skin coexistence.
            if (depth == 0 && (HandlingSkipDirectiveRegex.IsMatch(line) || MutatingOverrideDirectiveRegex.IsMatch(line)))
            {
                return false;
            }
        }

        return hasSkinActiveGuard;
    }

    public static IEnumerable<(string Command, string Value)> ExtractFileReferences(string iniText)
    {
        foreach (Match m in FileRefRegex.Matches(iniText))
        {
            var cmd = m.Groups[1].Value.Trim();
            var val = m.Groups[2].Value.Trim().Trim('"');
            yield return (cmd, val);
        }
    }

    public static bool HasDx12Marker(string iniText) => Dx12MarkerRegex.IsMatch(iniText);

    public static bool HasV3PreSkinMarker(string iniText) => V3PreSkinMarkerRegex.IsMatch(iniText);

    public static bool HasNativePaletteGate(string iniText) => NativePaletteGateRegex.IsMatch(iniText);

    public static bool HasReserveDirectDrawSlots(string iniText) => ReserveDirectDrawSlotsRegex.IsMatch(iniText);

    public static bool HasHuntingEnabled(string iniText) => HuntingEnabledRegex.IsMatch(iniText);

    public static bool IsModKeysLocked(string iniText)
    {
        var raw = FindSectionKeyValue(iniText, "DX12Gates", "mod_keys");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }
        return raw.Equals("0", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("false", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("off", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("no", StringComparison.OrdinalIgnoreCase);
    }

    public static string SetModKeysLocked(string iniText, bool locked)
    {
        var newLine = iniText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return UpsertSectionKey(iniText, "DX12Gates", "mod_keys", locked ? "0" : "1", newLine);
    }

    public static bool HasCheckForegroundWindow(string iniText)
    {
        var raw = FindSectionKeyValue(iniText, "System", "check_foreground_window");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }
        return raw.Equals("1", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("true", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("on", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    public static string SetCheckForegroundWindow(string iniText, bool enabled)
    {
        var newLine = iniText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return UpsertSectionKey(iniText, "System", "check_foreground_window", enabled ? "1" : "0", newLine);
    }

    public static bool HasExplicitLoggingSetting(string iniText)
    {
        return !string.IsNullOrWhiteSpace(FindSectionKeyValue(iniText, "Logging", "log_level"))
            || !string.IsNullOrWhiteSpace(FindSectionKeyValue(iniText, "Logging", "calls"))
            || !string.IsNullOrWhiteSpace(FindSectionKeyValue(iniText, "Logging", "debug"));
    }

    /// <summary>
    /// Ensures lightweight lifecycle/warning logging ([Logging] log_level = warning) is enabled
    /// when the user has not explicitly configured any [Logging] verbosity key yet.
    /// Existing explicit settings (including disabled / debug / calls=0) are always preserved.
    /// </summary>
    public static string EnsureDefaultWarningLogging(string iniText)
    {
        if (HasExplicitLoggingSetting(iniText))
        {
            return iniText;
        }

        var newLine = iniText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return UpsertSectionKey(iniText, "Logging", "log_level", "warning", newLine);
    }

    public static bool IsVerboseDebugLoggingEnabled(string iniText)
    {
        var logLevel = FindSectionKeyValue(iniText, "Logging", "log_level");
        if (!string.IsNullOrWhiteSpace(logLevel))
        {
            return logLevel.Equals("debug", StringComparison.OrdinalIgnoreCase);
        }

        var debugVal = FindSectionKeyValue(iniText, "Logging", "debug");
        if (string.IsNullOrWhiteSpace(debugVal))
        {
            return false;
        }

        return debugVal.Equals("1", StringComparison.OrdinalIgnoreCase)
            || debugVal.Equals("true", StringComparison.OrdinalIgnoreCase)
            || debugVal.Equals("on", StringComparison.OrdinalIgnoreCase)
            || debugVal.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    public static string SetVerboseDebugLogging(string iniText, bool enableDebug)
    {
        var newLine = iniText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var updated = UpsertSectionKey(iniText, "Logging", "log_level", enableDebug ? "debug" : "warning", newLine);
        if (!enableDebug && !string.IsNullOrWhiteSpace(FindSectionKeyValue(updated, "Logging", "debug")))
        {
            updated = UpsertSectionKey(updated, "Logging", "debug", "0", newLine);
        }
        return updated;
    }

    private static string? FindSectionKeyValue(string iniText, string sectionName, string key)
    {
        var headers = SectionRegex.Matches(iniText);
        var keyRegex = new Regex($@"^[ \t]*{Regex.Escape(key)}[ \t]*=[ \t]*([^;\r\n]*)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        string? lastValue = null;
        for (var i = 0; i < headers.Count; i++)
        {
            if (!headers[i].Groups[1].Value.Trim().Equals(sectionName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var start = headers[i].Index + headers[i].Length;
            var end = i + 1 < headers.Count ? headers[i + 1].Index : iniText.Length;
            var block = iniText[start..end];
            foreach (Match m in keyRegex.Matches(block))
            {
                lastValue = m.Groups[1].Value.Trim();
            }
        }
        return lastValue;
    }

    public static string EnsureV3Gates(string iniText)
    {
        var newLine = iniText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        iniText = NormalizeIncludeSlashes(iniText);
        iniText = UpsertSectionKey(iniText, "System", "reserve_direct_draw_slots", "1", newLine);
        iniText = UpsertSectionKey(iniText, "DX12Gates", "descriptor_native_palette_views", "1", newLine);
        return iniText;
    }

    public static string SetCaptureMode(string iniText, bool enabled)
    {
        var newLine = iniText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        iniText = NormalizeIncludeSlashes(iniText);
        iniText = UpsertSectionKey(iniText, "System", "reserve_direct_draw_slots", enabled ? "0" : "1", newLine);
        iniText = UpsertSectionKey(iniText, "DX12Gates", "descriptor_native_palette_views", enabled ? "0" : "1", newLine);
        if (enabled)
        {
            if (!HasHuntingEnabled(iniText))
            {
                iniText = UpsertSectionKey(iniText, "Hunting", "hunting", "2", newLine);
            }
        }
        else
        {
            iniText = RemoveOrDisableHuntingKey(iniText, newLine);
        }

        return iniText;
    }

    private static string RemoveOrDisableHuntingKey(string iniText, string newLine)
    {
        var headers = SectionRegex.Matches(iniText);
        for (var i = 0; i < headers.Count; i++)
        {
            if (headers[i].Groups[1].Value.Trim().Equals("Hunting", StringComparison.OrdinalIgnoreCase))
            {
                var headerStart = headers[i].Index;
                var start = headers[i].Index + headers[i].Length;
                var end = i + 1 < headers.Count ? headers[i + 1].Index : iniText.Length;
                var block = iniText[start..end];
                var cleanedBlock = Regex.Replace(
                    block,
                    @"^[ \t]*hunting[ \t]*=[ \t]*[^;\r\n]*(?:;[^\r\n]*)?(?:\r?\n|$)",
                    string.Empty,
                    RegexOptions.Multiline | RegexOptions.IgnoreCase);

                if (string.IsNullOrWhiteSpace(cleanedBlock))
                {
                    var before = iniText[..headerStart].TrimEnd('\r', '\n');
                    var after = iniText[end..].TrimStart('\r', '\n');
                    if (string.IsNullOrEmpty(after))
                    {
                        return before + newLine;
                    }
                    return before + newLine + newLine + after;
                }

                return string.Concat(iniText.AsSpan(0, start), cleanedBlock, iniText.AsSpan(end));
            }
        }

        return iniText;
    }

    public static IReadOnlyList<string> GetExtraLibraries(string iniText)
    {
        var raw = ReadGlobalSectionKey(iniText, "System", "extra_libraries", allowSemicolonList: true);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var items = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;
        foreach (var ch in raw)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (!inQuotes && ch == ';')
            {
                var token = sb.ToString().Trim();
                if (!string.IsNullOrEmpty(token))
                {
                    items.Add(token);
                }
                sb.Clear();
                continue;
            }

            sb.Append(ch);
        }

        var tail = sb.ToString().Trim();
        if (!string.IsNullOrEmpty(tail))
        {
            items.Add(tail);
        }

        return items;
    }

    public static string SetExtraLibraries(
        string iniText,
        IReadOnlyList<string> dllPaths,
        bool allowExtraSwapChainHooks = true,
        bool bypassForeignPrivateDevices = true)
    {
        var newLine = iniText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var cleanedPaths = dllPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().Trim('"'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (cleanedPaths.Count == 0)
        {
            iniText = RemoveSectionKey(iniText, "System", "extra_libraries", newLine);
            iniText = RemoveSectionKey(iniText, "System", "allow_extra_swapchain_hooks", newLine);
            iniText = RemoveSectionKey(iniText, "System", "bypass_foreign_private_devices", newLine);
            return iniText;
        }

        var formatted = string.Join("; ", cleanedPaths.Select(p => $"\"{p}\""));
        iniText = UpsertSectionKey(iniText, "System", "extra_libraries", formatted, newLine);
        iniText = UpsertSectionKey(iniText, "System", "allow_extra_swapchain_hooks", allowExtraSwapChainHooks ? "1" : "0", newLine);
        iniText = UpsertSectionKey(iniText, "System", "bypass_foreign_private_devices", bypassForeignPrivateDevices ? "1" : "0", newLine);
        return iniText;
    }

    private static string? ReadGlobalSectionKey(string iniText, string sectionName, string key, bool allowSemicolonList = false)
    {
        var headers = SectionRegex.Matches(iniText);
        var keyRegex = new Regex($@"^[ \t]*{Regex.Escape(key)}[ \t]*=[ \t]*([^\r\n]*)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        string? lastVal = null;
        for (var i = 0; i < headers.Count; i++)
        {
            if (!headers[i].Groups[1].Value.Trim().Equals(sectionName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var start = headers[i].Index + headers[i].Length;
            var end = i + 1 < headers.Count ? headers[i + 1].Index : iniText.Length;
            var block = iniText[start..end];
            foreach (Match m in keyRegex.Matches(block))
            {
                var rawVal = m.Groups[1].Value;
                lastVal = allowSemicolonList ? rawVal.Trim() : StripUnquotedIniComment(rawVal).Trim();
            }
        }

        return lastVal;
    }

    private static string StripUnquotedIniComment(string lineValue)
    {
        var inQuotes = false;
        for (var i = 0; i < lineValue.Length; i++)
        {
            if (lineValue[i] == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes && lineValue[i] == ';')
            {
                // Note: inside extra_libraries, unquoted ';' separates items unless preceded by comment;
                // only treat ';' as inline comment for non-list keys, so keep full line for extra_libraries.
                break;
            }
        }
        return lineValue;
    }

    private static string RemoveSectionKey(string iniText, string sectionName, string key, string newLine)
    {
        var headers = SectionRegex.Matches(iniText);
        for (var i = 0; i < headers.Count; i++)
        {
            if (headers[i].Groups[1].Value.Trim().Equals(sectionName, StringComparison.OrdinalIgnoreCase))
            {
                var headerStart = headers[i].Index;
                var start = headers[i].Index + headers[i].Length;
                var end = i + 1 < headers.Count ? headers[i + 1].Index : iniText.Length;
                var block = iniText[start..end];
                var cleanedBlock = Regex.Replace(
                    block,
                    $@"^[ \t]*{Regex.Escape(key)}[ \t]*=[ \t]*[^\r\n]*(?:\r?\n|$)",
                    string.Empty,
                    RegexOptions.Multiline | RegexOptions.IgnoreCase);

                if (string.IsNullOrWhiteSpace(cleanedBlock))
                {
                    var before = iniText[..headerStart].TrimEnd('\r', '\n');
                    var after = iniText[end..].TrimStart('\r', '\n');
                    return string.IsNullOrEmpty(after)
                        ? before + newLine
                        : before + newLine + newLine + after;
                }

                return string.Concat(iniText.AsSpan(0, start), cleanedBlock, iniText.AsSpan(end));
            }
        }

        return iniText;
    }

    private static string UpsertSectionKey(string iniText, string sectionName, string key, string value, string newLine)
    {
        var headers = SectionRegex.Matches(iniText);
        for (var i = 0; i < headers.Count; i++)
        {
            if (headers[i].Groups[1].Value.Trim().Equals(sectionName, StringComparison.OrdinalIgnoreCase))
            {
                var start = headers[i].Index + headers[i].Length;
                var end = i + 1 < headers.Count ? headers[i + 1].Index : iniText.Length;
                var block = iniText[start..end];
                var keyRegex = new Regex($@"^[ \t]*{Regex.Escape(key)}[ \t]*=[ \t]*[^;\r\n]*", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                string updatedBlock;
                if (keyRegex.IsMatch(block))
                {
                    updatedBlock = keyRegex.Replace(block, $"{key} = {value}", 1);
                }
                else
                {
                    updatedBlock = newLine + $"{key} = {value}" + (string.IsNullOrEmpty(block) ? newLine : block);
                }
                return string.Concat(iniText.AsSpan(0, start), updatedBlock, iniText.AsSpan(end));
            }
        }

        return iniText.TrimEnd('\r', '\n') + newLine + newLine + $"[{sectionName}]" + newLine + $"{key} = {value}" + newLine;
    }

    private static readonly Regex ConstantsSectionRegex = new(
        @"^\[[ \t]*Constants[ \t]*\][ \t]*\r?\n(.*?)(?=^\[|\z)",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GlobalVarDeclRegex = new(
        @"^[ \t]*global[ \t]+(?:(persist)[ \t]+)?(\$[A-Za-z0-9_]+)(?:[ \t]*=[ \t]*([^;\r\n]+))?",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> UiInternalVarNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "menu", "final_x_off", "final_y_off", "window_width", "window_height",
        "mouse_clicked", "mouse_hold", "is_dragging", "drag_start_x", "drag_start_y",
        "new_x_off", "new_y_off", "x_off_off", "y_off_off", "last_mx", "last_my", "mx", "my"
    };

    public static IReadOnlyList<ModVariableSpec> ExtractVariables(string iniText)
    {
        var defaults = new Dictionary<string, (double Value, bool IsPersistent)>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        foreach (Match cSec in ConstantsSectionRegex.Matches(iniText))
        {
            foreach (Match decl in GlobalVarDeclRegex.Matches(cSec.Groups[1].Value))
            {
                var isPersist = decl.Groups[1].Success;
                var rawVar = decl.Groups[2].Value.Trim();
                var rawVal = decl.Groups[3].Success ? decl.Groups[3].Value.Trim() : "0";
                var parsedVal = double.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var num)
                    ? num
                    : 0d;

                if (!defaults.ContainsKey(rawVar))
                {
                    order.Add(rawVar);
                }
                defaults[rawVar] = (parsedVal, isPersist);
            }
        }

        // Collect key bindings and cycle states per variable.
        var keyInfo = new Dictionary<string, (string FormattedKey, string KeyType, List<double> Values)>(StringComparer.OrdinalIgnoreCase);
        foreach (Match section in KeySectionRegex.Matches(iniText))
        {
            var body = section.Groups[2].Value;
            var keyMatch = KeyLineRegex.Match(body);
            var formattedKey = keyMatch.Success ? FormatKeyBinding(keyMatch.Groups[1].Value.Trim()) : string.Empty;
            var typeMatch = TypeLineRegex.Match(body);
            var keyType = typeMatch.Success ? typeMatch.Groups[1].Value.Trim().ToLowerInvariant() : "cycle";

            foreach (Match assign in VarAssignRegex.Matches(body))
            {
                var rawVar = assign.Groups[1].Value.Trim();
                var rawStates = assign.Groups[2].Value.Trim();
                var parsedStates = new List<double>();
                foreach (var token in rawStates.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var sv)
                        && !parsedStates.Contains(sv))
                    {
                        parsedStates.Add(sv);
                    }
                }

                if (!defaults.ContainsKey(rawVar))
                {
                    order.Add(rawVar);
                    defaults[rawVar] = (parsedStates.Count > 0 ? parsedStates[0] : 0d, false);
                }

                if (!keyInfo.TryGetValue(rawVar, out var existing))
                {
                    keyInfo[rawVar] = (formattedKey, keyType, parsedStates);
                }
                else
                {
                    foreach (var sv in parsedStates)
                    {
                        if (!existing.Values.Contains(sv))
                        {
                            existing.Values.Add(sv);
                        }
                    }
                    if (string.IsNullOrEmpty(existing.FormattedKey) && !string.IsNullOrEmpty(formattedKey))
                    {
                        keyInfo[rawVar] = (formattedKey, existing.KeyType, existing.Values);
                    }
                }
            }
        }

        var specs = new List<ModVariableSpec>();
        foreach (var rawVar in order)
        {
            var (defVal, isPersist) = defaults[rawVar];
            var hasKey = keyInfo.TryGetValue(rawVar, out var ki);
            if (!isPersist && !hasKey)
            {
                continue;
            }

            var bare = rawVar.TrimStart('$');
            var isUi = UiInternalVarNames.Contains(bare)
                || bare.StartsWith("active", StringComparison.OrdinalIgnoreCase)
                || bare.StartsWith("button_", StringComparison.OrdinalIgnoreCase)
                || bare.StartsWith("ui_", StringComparison.OrdinalIgnoreCase);

            var values = hasKey && ki.Values.Count > 0
                ? ki.Values.ToList()
                : new List<double> { 0d, 1d };
            if (!values.Contains(defVal))
            {
                values.Insert(0, defVal);
            }

            var label = FriendlyVarNames.TryGetValue(bare, out var cn)
                ? $"{cn} ({bare})"
                : bare;

            specs.Add(new ModVariableSpec(
                rawVar,
                label,
                defVal,
                values,
                hasKey && !string.IsNullOrWhiteSpace(ki.FormattedKey) ? ki.FormattedKey : null,
                hasKey ? ki.KeyType : "persist",
                isPersist,
                isUi));
        }

        return specs;
    }

    public static string BuildUserIniVarKey(string relativeIncludePath, string variableName)
    {
        var winRel = ToWindowsIncludePath(relativeIncludePath).ToLowerInvariant();
        var bare = variableName.Trim().TrimStart('$').ToLowerInvariant();
        return $@"$\{winRel}\{bare}";
    }

    public static Dictionary<string, double> ReadUserIniVariables(string userIniText, string relativeIncludePath)
    {
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(userIniText) || string.IsNullOrWhiteSpace(relativeIncludePath))
        {
            return result;
        }

        var prefix = $@"$\{ToWindowsIncludePath(relativeIncludePath).ToLowerInvariant()}\";
        foreach (var rawLine in userIniText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= prefix.Length)
            {
                continue;
            }

            var bareName = line[prefix.Length..eq].Trim();
            var rawVal = line[(eq + 1)..].Split(';')[0].Trim();
            if (double.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                result["$" + bareName] = parsed;
            }
        }

        return result;
    }

    public static string UpsertUserIniVariables(
        string userIniText,
        string relativeIncludePath,
        IReadOnlyDictionary<string, double> values)
    {
        if (values.Count == 0)
        {
            return userIniText;
        }

        var newLine = userIniText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var updated = string.IsNullOrWhiteSpace(userIniText)
            ? $"[Constants]{newLine}"
            : userIniText;

        foreach (var (varName, val) in values)
        {
            var fullKey = BuildUserIniVarKey(relativeIncludePath, varName);
            var formatted = FormatIniNumber(val);
            updated = UpsertSectionKey(updated, "Constants", fullKey, formatted, newLine);
        }

        return updated;
    }

    public static string FormatIniNumber(double value)
    {
        if (Math.Abs(value - Math.Round(value)) < 1e-6)
        {
            return ((long)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
        }
        return value.ToString("0.######", CultureInfo.InvariantCulture);
    }

    public static string DecodeUtf8(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }
        return Encoding.UTF8.GetString(bytes);
    }
}
