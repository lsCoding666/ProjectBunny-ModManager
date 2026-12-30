using System.Text;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services.Converter;

internal sealed record ParsedIniDoc(
    string RelativePosixPath,
    string BaseDirPosix,
    string RawText,
    List<(string Name, string Body)> Sections);

internal sealed record VbVariantPair(
    string? Condition,
    string PositionResource,
    string BlendResource);

internal sealed record VbGroupInfo(
    string SourceIni,
    string SectionName,
    string Body,
    string Dx11Hash,
    string? PositionResource,
    string? BlendResource,
    string? TexcoordResource,
    string? TexcoordSectionBody,
    List<string> ActiveFlags,
    List<VbVariantPair> Variants,
    string? TexcoordDx11Hash = null,
    List<(int Slot, string ResourceName)>? ExtraTextureBindings = null,
    List<string>? So0AliasResources = null,
    string? VlrDx11Hash = null);

internal sealed record IbDrawInfo(
    string SourceIni,
    string SectionName,
    string Body,
    string Dx11Hash,
    int FirstIndex,
    int? IndexCount,
    string? IndexResource,
    string? InlineVb1Texcoord,
    bool IsNullIb = false,
    List<(string SlotKind, string RawBody, string? Dx11TexHash)>? SiblingTextures = null,
    bool IsSkipOnlyPreSkinProducer = false,
    List<(IbDrawInfo Draw, CharacterPartProfile ProducerPart, PartDrawRange ProducerRange)>? CrossPartBorrowedDraws = null);

internal sealed record PureTexOverrideInfo(
    string SourceIni,
    string SectionName,
    string Body,
    string Dx11Hash,
    bool IsSkipOnly = false,
    bool IsFlagOnly = false,
    IReadOnlyList<string>? AssociatedSkinTextureIbHashes = null);

internal sealed record EmittedPreSkinInfo(
    string PartId,
    string SkinnedOutRes,
    string? TexcoordBlock,
    string? BlendBlock,
    int VertexCount,
    int PosStride,
    int BlendStride,
    string? PrimaryTexcoordVfs,
    int PrimaryTexcoordStride,
    string? PrimaryBlendVfs,
    Dictionary<string, string>? TexcoordRenameMap = null);

internal sealed record CrossPartSo0MergePlan(
    List<string> MergeShaderNames,
    string MergedOutResName,
    string MergedTexcoordResName,
    string MergedBlendResName,
    string MergedIndexResName,
    Dictionary<int, (int Count, int Start, int Base)> LineDrawRemap);

internal sealed record ShapeKeyStep(
    bool IsAnim,
    string ParamExpr,
    string ShapeResource,
    string? Condition,
    List<string> PreStatements);

internal sealed record ShapeKeyPipeline(
    string TargetPosResource,
    string BasePosResource,
    List<ShapeKeyStep> Steps,
    HashSet<string> SourceShaderNames);

internal sealed record LiveMorphRetargetPipeline(
    string OutputMorphedResource,
    string BasisPosResource,
    string TargetCurrentResource,
    string WeightsResource,
    string RecoverSectionName,
    string RecoverHlslVfsPath,
    int RecoverTargetSlot,
    List<(int Slot, string ResourceName)> RecoverExtraSrvs,
    int RecoverWeightsUavSlot,
    (int X, int Y, int Z) RecoverDispatch,
    string ApplySectionName,
    string ApplyHlslVfsPath,
    int ApplyBasisSlot,
    List<(int Slot, string ResourceName)> ApplyExtraSrvs,
    int ApplyWeightsSrvSlot,
    int ApplyResultUavSlot,
    (int X, int Y, int Z) ApplyDispatch);

internal sealed record TextureComputeShaderInfo(
    string IniPath,
    string BaseDir,
    string Name,
    string Body,
    string CsRelPath,
    string HlslVfsPath);

internal sealed record Dx11FrontendIr(
    bool HasActiveInis,
    bool AnyDx12,
    bool HasCustomHlsl,
    List<string> Blockers,
    List<string> Warnings,
    List<ParsedIniDoc> Inis,
    List<VbGroupInfo> VbGroups,
    Dictionary<string, (string Ini, string Res, string Body)> TexcoordByHash,
    Dictionary<(string Ini, string Stem), string> VlrByStem,
    List<IbDrawInfo> IbDraws,
    List<PureTexOverrideInfo> PureTexOverrides,
    Dictionary<string, string> AllClassicTexByHash,
    int AttachedClassicXxmiCount,
    bool HasAnyZzmiTextureSlot,
    Dictionary<(string Ini, string Name), Dictionary<string, string>> ResourcesByKey,
    List<string> ActiveFlagsToInject,
    Dictionary<string, ShapeKeyPipeline> ShapeKeyPipelines,
    HashSet<string> StrippedSectionNames,
    Dictionary<string, LiveMorphRetargetPipeline> LiveMorphPipelines,
    Dictionary<string, TextureComputeShaderInfo> TextureComputeShaders,
    HashSet<string> IbWrapperHasDrawAutoHashes,
    HashSet<string> IbWrapperHasUnconditionalSkipHashes);

internal sealed record MatchedSkinTarget(
    CharacterProfile Profile,
    CharacterSkinProfile Skin,
    string DisambiguationPrefix);

internal sealed record Dx11MatchedModIr(
    AutoConvertPreflightReport Report,
    List<ParsedIniDoc> Inis,
    CharacterProfile? SelectedProfile,
    CharacterSkinProfile? SelectedSkin,
    List<(IbDrawInfo Draw, CharacterPartProfile Part, PartDrawRange Range, VbGroupInfo? VbGroup)> MatchedDraws,
    List<(PureTexOverrideInfo Override, CharacterPartProfile Part, string? TargetSlot)> MatchedPureTextures,
    List<string> ActiveFlagsToInject,
    Dictionary<string, ShapeKeyPipeline> ShapeKeyPipelines,
    HashSet<string> StrippedSectionNames,
    Dictionary<string, LiveMorphRetargetPipeline>? LiveMorphPipelines = null,
    Dictionary<string, TextureComputeShaderInfo>? TextureComputeShaders = null,
    HashSet<string>? IbWrapperHasDrawAutoHashes = null,
    HashSet<string>? IbWrapperHasUnconditionalSkipHashes = null,
    IReadOnlyList<MatchedSkinTarget>? AdditionalTargets = null,
    HashSet<string>? PrimarySkinDx12IbHashes = null);

internal sealed record BuiltPackageInfo(string ModId, string EntryIniPath);

internal static class Dx11IniSyntax
{
    public static readonly Regex SectionRegex = new(
        @"^[ \t]*\[[ \t]*([^\]\r\n]+)[ \t]*\][ \t]*\r?\n(.*?)(?=^(?:[ \t]*\[|[ \t]*//+[ \t]*\[)|\z)",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.Compiled);

    public static readonly Regex AssignmentRegex = new(
        @"^[ \t]*([\w.\\-]+)[ \t]*=[ \t]*([^;\r\n]+)",
        RegexOptions.Multiline | RegexOptions.Compiled);

    public static readonly Regex DrawIndexedRegex = new(
        @"drawindexed[ \t]*=[ \t]*(\d+)[ \t]*,[ \t]*(\d+)[ \t]*,[ \t]*(-?\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex LodNamedRangeRegex = new(
        @"^TextureOverride_LOD\d+\.[0-9a-f]{8}_(\d+)_(\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex HlslShaderBindRegex = new(
        @"^[ \t]*(?:cs|ps|vs|gs|hs|ds)[ \t]*=[ \t]*([^;\r\n]+\.(?:hlsl|cso|dxil|dxbc|asm|txt))\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex ZzmiSlotRegex = new(
        @"^([ \t]*)(?!Resource\\RabbitFX\\GlowMap\b)Resource\\(?:ZZMI|RabbitFX)\\(Diffuse|NormalMap|LightMap|MaterialMap|GlowMap)[ \t]*=[ \t]*(?:ref[ \t]+|copy[ \t]+)?([^\s;]+)([^\r\n]*)$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex TtlDrawRunRegex = new(
        @"^([ \t]*)(?:(?:pre|post)[ \t]+)?run[ \t]*=[ \t]*CommandList\\TTL\\(?:Draw|D|Transparency|T|Component|C)\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex TtlDirectiveRegex = new(
        @"^[ \t]*(?:\$\\TTL\\|Resource\\TTL\\|(?:(?:pre|post)[ \t]+)?run[ \t]*=[ \t]*CommandList\\TTL\\)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex TtlUsageRegex = new(
        @"(?:\$\\TTL\\|Resource\\TTL\\|CommandList\\TTL\\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex RabbitFxRunRegex = new(
        @"^([ \t]*)(?:(?:pre|post)[ \t]+)?run[ \t]*=[ \t]*CommandList\\RabbitFX\\Run\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex GlobalDeclRegex = new(
        @"^[ \t]*global(?:[ \t]+persist)?[ \t]+(\$[A-Za-z0-9_]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex ActiveSetRegex = new(
        @"^[ \t]*(?:(?:pre|post)[ \t]+)?(\$[A-Za-z0-9_]*active[A-Za-z0-9_]*)[ \t]*=[ \t]*[1-9]\d*\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex TopLevelFlagSetRegex = new(
        @"^[ \t]*(?:(?:pre|post)[ \t]+)?(\$[A-Za-z0-9_]+)[ \t]*=[ \t]*([0-9]+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<(string Name, string Body)> ParseSections(string iniText)
    {
        var list = new List<(string, string)>();
        foreach (Match m in SectionRegex.Matches(iniText))
        {
            list.Add((m.Groups[1].Value.Trim(), m.Groups[2].Value));
        }
        return list;
    }

    public static Dictionary<string, string> ParseAssignments(string body)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var topLevelKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var depth = 0;
        foreach (var rawLine in body.Split(['\r', '\n']))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;
            if (Regex.IsMatch(trimmed, @"^if\b", RegexOptions.IgnoreCase))
            {
                depth++;
                continue;
            }
            if (Regex.IsMatch(trimmed, @"^endif\b", RegexOptions.IgnoreCase))
            {
                if (depth > 0) depth--;
                continue;
            }
            if (Regex.IsMatch(trimmed, @"^(?:elif|else\s+if|else)\b", RegexOptions.IgnoreCase))
            {
                continue;
            }

            var m = AssignmentRegex.Match(rawLine);
            if (!m.Success) continue;
            var key = m.Groups[1].Value.Trim();
            var val = m.Groups[2].Value.Trim();
            if (depth == 0)
            {
                map[key] = val;
                topLevelKeys.Add(key);
            }
            else if (!topLevelKeys.Contains(key) && !map.ContainsKey(key))
            {
                map[key] = val;
            }
        }
        return map;
    }

    public static string? CleanRef(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith("ref ", StringComparison.OrdinalIgnoreCase)) s = s[4..].Trim();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }
        return sb.ToString();
    }

    public static string GetPosixParent(string posixPath)
    {
        var idx = posixPath.LastIndexOf('/');
        return idx < 0 ? string.Empty : posixPath[..idx];
    }

    public static string ExtractMeshStem(string sectionName)
    {
        var s = Regex.Replace(sectionName, @"^TextureOverride(?:_VB_|_IB_|_LOD\d+\.)?", string.Empty, RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"(?:Blend|Texcoord|Position|VertexLimitRaise|Draw|A|B|C|D|_[0-9]+_[0-9]+)$", string.Empty, RegexOptions.IgnoreCase);
        return s.Trim('_', '.').ToLowerInvariant();
    }

    public static readonly Regex PsFilterSlotRegex = new(
        @"^([ \t]*)(?:(?:pre|post)[ \t]+)?ps-t\[([^\]]+)\][ \t]*=[ \t]*(?:(?:ref|copy)[ \t]+)?([^\s;]+)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool TryInferSemanticFromFilterName(string filterName, out string semanticKind)
    {
        var lower = filterName.Trim().ToLowerInvariant();
        if (lower.Contains("normalmap") || lower.EndsWith("normal"))
        {
            semanticKind = "NormalMap";
            return true;
        }
        if (lower.Contains("lightmap") || lower.EndsWith("light"))
        {
            semanticKind = "LightMap";
            return true;
        }
        if (lower.Contains("materialmap") || lower.EndsWith("material"))
        {
            semanticKind = "MaterialMap";
            return true;
        }
        if (lower.Contains("glowmap") || lower.Contains("emissive") || lower.EndsWith("glow"))
        {
            semanticKind = "GlowMap";
            return true;
        }
        if (lower.Contains("diffuse") || lower.Contains("albedo") || lower.Contains("basecolor") || lower.EndsWith("color"))
        {
            semanticKind = "Diffuse";
            return true;
        }
        semanticKind = string.Empty;
        return false;
    }

    public static bool ContainsTextureBinding(string body) =>
        Regex.IsMatch(body, @"^[ \t]*(?:this|ps-t\d+|ps-t\[[^\]]+\]|Resource\\ZZMI\\[A-Za-z0-9_]+|Resource\\RabbitFX\\(?:Diffuse|NormalMap|LightMap|MaterialMap))[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    /// <summary>
    /// Detects a DX11 TextureOverride body whose sole rendering action is hiding a texture/effect via `this = null`
    /// (optionally inside `if/elif/else/endif` blocks or alongside `CommandListSkinTexture` / `$var = ...`),
    /// with no non-null texture/buffer bindings or draw calls.
    /// </summary>
    public static bool IsPureNullTextureHideBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;

        var sawThisNull = false;
        foreach (var raw in body.Split(['\r', '\n']))
        {
            var t = raw.Split(';')[0].Trim();
            if (string.IsNullOrEmpty(t)) continue;

            if (Regex.IsMatch(t, @"^this[ \t]*=[ \t]*(?:ref[ \t]+)?null$", RegexOptions.IgnoreCase))
            {
                sawThisNull = true;
                continue;
            }

            if (Regex.IsMatch(t, @"^(?:hash|match_priority|match_first_index|match_index_count|filter_index|checktextureoverride)[ \t]*=", RegexOptions.IgnoreCase))
            {
                continue;
            }

            if (Regex.IsMatch(t, @"^(?:if\b|elif\b|else[ \t]+if\b|else$|endif$)", RegexOptions.IgnoreCase))
            {
                continue;
            }

            if (Regex.IsMatch(t, @"^(?:(?:local|pre|post)[ \t]+)?\$[A-Za-z0-9_]+[ \t]*=", RegexOptions.IgnoreCase))
            {
                continue;
            }

            if (Regex.IsMatch(t, @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*CommandListSkinTexture$", RegexOptions.IgnoreCase))
            {
                continue;
            }

            return false;
        }

        return sawThisNull;
    }

    public static string RewritePureNullTextureHideToHandlingSkip(string body) =>
        Regex.Replace(
            body,
            @"^([ \t]*)this[ \t]*=[ \t]*(?:ref[ \t]+)?null(?=[ \t]*(?:;|$))",
            "$1handling = skip",
            RegexOptions.Multiline | RegexOptions.IgnoreCase);

    public static string ResolveTextureSlot(string kind, Dictionary<string, string>? slotMap)
    {
        if (slotMap is not null && slotMap.TryGetValue(kind, out var custom))
        {
            return custom;
        }

        if (kind.StartsWith("ps-t", StringComparison.OrdinalIgnoreCase))
        {
            return kind.ToLowerInvariant();
        }

        var lower = kind.ToLowerInvariant();
        if (lower.StartsWith("wenginefx", StringComparison.Ordinal) || lower.StartsWith("glowmap", StringComparison.Ordinal))
        {
            return "ps-t7";
        }

        return lower switch
        {
            "diffuse" => "ps-t3",
            "normalmap" => "ps-t4",
            "lightmap" => "ps-t5",
            "materialmap" => "ps-t6",
            "glowmap" or "glowgradient" => "ps-t7",
            _ => "ps-t3"
        };
    }

    public static HashSet<string> CollectBoundPsSlots(string body, Dictionary<string, string>? slotMap)
    {
        var slots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(body, @"^[ \t]*(ps-t\d+)[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            slots.Add(m.Groups[1].Value.Trim());
        }
        foreach (Match m in Regex.Matches(body, @"^[ \t]*(?:Resource\\ZZMI\\(Diffuse|NormalMap|LightMap|MaterialMap|GlowMap\d*|GlowGradient|WengineFx\d*)|Resource\\RabbitFX\\(Diffuse|NormalMap|LightMap|MaterialMap))[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            var kind = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            slots.Add(ResolveTextureSlot(kind.Trim(), slotMap));
        }
        foreach (Match m in Regex.Matches(body, @"^[ \t]*(?:(?:pre|post)[ \t]+)?ps-t\[([^\]]+)\][ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            if (TryInferSemanticFromFilterName(m.Groups[1].Value, out var kind))
            {
                slots.Add(ResolveTextureSlot(kind, slotMap));
            }
        }
        return slots;
    }

    public static string NegateConditionExpr(string expr)
    {
        var t = expr.Trim();
        // Avoid unary `!` which some 3DMigoto expression versions reject; rewrite simple comparisons directly.
        if (!t.Contains("&&") && !t.Contains("||"))
        {
            var seq = Regex.Match(t, @"^(.+?)\s*===\s*(.+)$");
            if (seq.Success) return $"{seq.Groups[1].Value.Trim()} !== {seq.Groups[2].Value.Trim()}";
            var sneq = Regex.Match(t, @"^(.+?)\s*!==\s*(.+)$");
            if (sneq.Success) return $"{sneq.Groups[1].Value.Trim()} === {sneq.Groups[2].Value.Trim()}";
            var eq = Regex.Match(t, @"^(.+?)\s*==\s*(.+)$");
            if (eq.Success) return $"{eq.Groups[1].Value.Trim()} != {eq.Groups[2].Value.Trim()}";
            var neq = Regex.Match(t, @"^(.+?)\s*!=\s*(.+)$");
            if (neq.Success) return $"{neq.Groups[1].Value.Trim()} == {neq.Groups[2].Value.Trim()}";
        }
        return $"({t}) == 0";
    }

    public static string SanitizeUnbalancedControlFlow(string body)
    {
        var outLines = new List<string>();
        var depth = 0;
        foreach (var raw in body.Split(['\r', '\n']))
        {
            var t = raw.Trim();
            if (Regex.IsMatch(t, @"^if\b", RegexOptions.IgnoreCase))
            {
                depth++;
                outLines.Add(raw);
            }
            else if (Regex.IsMatch(t, @"^(?:elif|else\s+if)\b", RegexOptions.IgnoreCase))
            {
                if (depth > 0)
                {
                    outLines.Add(raw);
                }
                else
                {
                    // Mod authors occasionally write `elif $var == 0 ... elif $var == 1 ... endif`
                    // without a leading `if`. Promote an orphaned depth-0 `elif`/`else if` with a
                    // condition to `if` instead of stripping the entire branch header (which would
                    // otherwise execute all mutually-exclusive variants simultaneously).
                    var promoted = Regex.Replace(raw, @"^([ \t]*)(?:elif|else[ \t]+if)\b", "$1if", RegexOptions.IgnoreCase);
                    depth++;
                    outLines.Add(promoted);
                }
            }
            else if (Regex.IsMatch(t, @"^else\b", RegexOptions.IgnoreCase))
            {
                if (depth > 0) outLines.Add(raw);
            }
            else if (Regex.IsMatch(t, @"^endif\b", RegexOptions.IgnoreCase))
            {
                if (depth > 0)
                {
                    depth--;
                    outLines.Add(raw);
                }
            }
            else
            {
                outLines.Add(raw);
            }
        }
        while (depth > 0)
        {
            outLines.Add("endif");
            depth--;
        }
        return string.Join(Environment.NewLine, outLines).TrimEnd();
    }

    public static bool HasTopLevelHandlingSkip(string body)
    {
        var depth = 0;
        foreach (var raw in body.Split(['\r', '\n']))
        {
            var t = raw.Split(';')[0].Trim();
            if (string.IsNullOrEmpty(t)) continue;
            if (Regex.IsMatch(t, @"^if\b", RegexOptions.IgnoreCase)) { depth++; continue; }
            if (Regex.IsMatch(t, @"^endif\b", RegexOptions.IgnoreCase)) { if (depth > 0) depth--; continue; }
            if (depth == 0 && Regex.IsMatch(t, @"^handling\s*=\s*skip\b", RegexOptions.IgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool HasTopLevelAssignment(string body, string key)
    {
        var depth = 0;
        foreach (var raw in body.Split(['\r', '\n']))
        {
            var t = raw.Split(';')[0].Trim();
            if (string.IsNullOrEmpty(t)) continue;
            if (Regex.IsMatch(t, @"^if\b", RegexOptions.IgnoreCase)) { depth++; continue; }
            if (Regex.IsMatch(t, @"^endif\b", RegexOptions.IgnoreCase)) { if (depth > 0) depth--; continue; }
            if (depth == 0 && Regex.IsMatch(t, $@"^{Regex.Escape(key)}\s*=", RegexOptions.IgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static List<(int Count, int Start, int Base)> CollectDrawCalls(
        string body,
        Dictionary<string, string> callableSections)
    {
        var draws = new List<(int, int, int)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(string text)
        {
            int? ttlArg1 = null;
            int? ttlArg2 = null;
            int? ttlArg3 = null;
            foreach (var rawLine in text.Split(['\r', '\n']))
            {
                var line = rawLine.Split(';')[0].Trim();
                if (string.IsNullOrEmpty(line)) continue;

                var ttlArgMatch = Regex.Match(line, @"^\$\\TTL\\(_1|_2|_3)[ \t]*=[ \t]*(-?\d+)", RegexOptions.IgnoreCase);
                if (ttlArgMatch.Success && int.TryParse(ttlArgMatch.Groups[2].Value, out var ttlVal))
                {
                    switch (ttlArgMatch.Groups[1].Value.ToLowerInvariant())
                    {
                        case "_1": ttlArg1 = ttlVal; break;
                        case "_2": ttlArg2 = ttlVal; break;
                        case "_3": ttlArg3 = ttlVal; break;
                    }
                    continue;
                }
                if (TtlDrawRunRegex.IsMatch(line))
                {
                    if (ttlArg1 is > 0)
                    {
                        draws.Add((ttlArg1.Value, ttlArg2 ?? 0, ttlArg3 ?? 0));
                    }
                    ttlArg1 = ttlArg2 = ttlArg3 = null;
                    continue;
                }

                var dm = DrawIndexedRegex.Match(line);
                if (dm.Success)
                {
                    draws.Add((int.Parse(dm.Groups[1].Value), int.Parse(dm.Groups[2].Value), int.Parse(dm.Groups[3].Value)));
                    continue;
                }

                var rm = Regex.Match(line, @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*((?:CustomShader|CommandList)[^\s;]+)", RegexOptions.IgnoreCase);
                if (rm.Success)
                {
                    var target = rm.Groups[1].Value.Trim();
                    if (visited.Add(target) && callableSections.TryGetValue(target, out var childBody))
                    {
                        Visit(childBody);
                    }
                }
            }
        }

        Visit(body);
        return draws;
    }

    public static bool HasTransitiveDrawCall(
        string body,
        Dictionary<string, string> callableSections)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool Visit(string text)
        {
            foreach (var rawLine in text.Split(['\r', '\n']))
            {
                var line = rawLine.Split(';')[0].Trim();
                if (string.IsNullOrEmpty(line)) continue;

                if (Regex.IsMatch(line, @"^(?:drawindexed|draw)\s*=", RegexOptions.IgnoreCase)
                    || TtlDrawRunRegex.IsMatch(line)
                    || Regex.IsMatch(line, @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*CommandList\\PB\\(?:TTLDraw|RFXDraw)\b", RegexOptions.IgnoreCase))
                {
                    return true;
                }

                var rm = Regex.Match(line, @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^;\r\n]+)", RegexOptions.IgnoreCase);
                if (rm.Success)
                {
                    var target = rm.Groups[1].Value.Trim();
                    if (target.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!callableSections.TryGetValue(target, out var csBody) || Visit(csBody))
                        {
                            return true;
                        }
                    }
                    else if (target.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                             && visited.Add(target)
                             && callableSections.TryGetValue(target, out var cmdBody)
                             && Visit(cmdBody))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        return Visit(body);
    }
}
