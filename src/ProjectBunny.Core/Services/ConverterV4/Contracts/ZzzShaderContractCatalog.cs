using System.Text.RegularExpressions;

namespace ProjectBunny.Core.Services.ConverterV4.Contracts;

public sealed record ZzzShaderFilterContract(
    string SectionName,
    string ShaderHash,
    int FilterIndex,
    bool CheckTextureOverrideIb = false);

/// <summary>
/// Canonical Zenless Zone Zero 3.x DX12 pixel-shader hash &amp; filter_index contracts,
/// plus deterministic AST expression rewrites translating DX11 ZZMI SlotFix / GBuffer probes
/// into fast native DX12 <c>ps == 1..4</c> pass checks.
/// </summary>
public static class ZzzShaderContractCatalog
{
    public const int FilterCharMainColor = 1;
    public const int FilterCharOutline = 2;
    public const int FilterFaceMainColor = 3;
    public const int FilterFaceOutline = 4;

    public static IReadOnlyList<ZzzShaderFilterContract> CharacterMainColorShaders =>
        BuildContractsFromCatalog(FilterCharMainColor, "ShaderOverride_PS_CharColor");

    public static ZzzShaderFilterContract CharacterOutlineShader =>
        CharacterOutlineShaders[0];

    public static IReadOnlyList<ZzzShaderFilterContract> CharacterOutlineShaders =>
        BuildContractsFromCatalog(FilterCharOutline, "ShaderOverride_PS_CharOutline");

    public static IReadOnlyList<ZzzShaderFilterContract> OverworldFaceColorShaders =>
        BuildContractsFromCatalog(FilterFaceMainColor, "ShaderOverride_PS_Face");

    private static IReadOnlyList<ZzzShaderFilterContract> BuildContractsFromCatalog(int filterIndex, string sectionPrefix)
    {
        var catalog = GlobalShaderCatalogService.Default.LoadEffectiveCatalog();
        var list = new List<ZzzShaderFilterContract>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var grp in catalog.PixelShaderFilters.Values)
        {
            if (grp.FilterIndex != filterIndex || grp.Hashes is null) continue;
            foreach (var raw in grp.Hashes)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var h = raw.Trim().ToLowerInvariant();
                if (!seen.Add(h)) continue;
                var shortHash = h.Length >= 6 ? h[..6] : h;
                var secName = filterIndex == FilterCharOutline && list.Count == 0
                    ? "ShaderOverride_PS_CharOutline"
                    : $"{sectionPrefix}_{shortHash}";
                list.Add(new ZzzShaderFilterContract(secName, h, filterIndex));
            }
        }

        if (list.Count == 0)
        {
            // Fallback to built-in default if catalog group was empty.
            var fallback = GlobalShaderCatalogService.CreateBuiltInDefault();
            foreach (var grp in fallback.PixelShaderFilters.Values)
            {
                if (grp.FilterIndex != filterIndex || grp.Hashes is null) continue;
                foreach (var h in grp.Hashes)
                {
                    if (!seen.Add(h)) continue;
                    var shortHash = h.Length >= 6 ? h[..6] : h;
                    var secName = filterIndex == FilterCharOutline && list.Count == 0
                        ? "ShaderOverride_PS_CharOutline"
                        : $"{sectionPrefix}_{shortHash}";
                    list.Add(new ZzzShaderFilterContract(secName, h, filterIndex));
                }
            }
        }

        return list;
    }

    private static readonly Regex NegatedSlotFixOutlineRegex = new(
        @"!\s*\$\\SlotFix\\is_outline_shader\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SlotFixOutlineRegex = new(
        @"\$\\SlotFix\\is_outline_shader\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NegatedSlotFixColorRegex = new(
        @"!\s*\$\\SlotFix\\is_color_shader\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SlotFixColorRegex = new(
        @"\$\\SlotFix\\is_color_shader\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DrawTypeSkinnedClauseRegex = new(
        @"\(?\s*DRAW_TYPE\s*==\s*[24]\s*\|\|\s*DRAW_TYPE\s*==\s*[24]\s*\)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool ContainsSlotFixShaderPredicate(string? expr) =>
        !string.IsNullOrEmpty(expr)
        && expr.Contains(@"\SlotFix\is_", StringComparison.OrdinalIgnoreCase);

    public static string RewritePredicateExpression(
        string expr,
        IReadOnlySet<string>? prunedShadowFilterLiterals = null,
        bool neutralize3dGbufferPassProbes = false,
        bool foldSkinnedDrawTypeToTrue = false)
    {
        if (string.IsNullOrWhiteSpace(expr))
        {
            return expr;
        }

        var work = expr;

        // 1. Rewrite pruned DX11 ShaderRegex shadow-caster filter_index literals (`ps == 9257.0625` -> `0`, `ps != 9257.0625` -> `1`).
        if (prunedShadowFilterLiterals is { Count: > 0 })
        {
            foreach (var lit in prunedShadowFilterLiterals)
            {
                var esc = Regex.Escape(lit);
                work = Regex.Replace(work, $@"\b(?:ps|vs)\s*===\?\s*{esc}\b", "0", RegexOptions.IgnoreCase);
                work = Regex.Replace(work, $@"\b(?:ps|vs)\s*!==?\s*{esc}\b", "1", RegexOptions.IgnoreCase);
            }
        }

        // 2. Rewrite ZZMI SlotFix shader predicates into native DX12 `filter_index` checks (`1..4`).
        if (work.Contains(@"\SlotFix\", StringComparison.OrdinalIgnoreCase))
        {
            work = NegatedSlotFixOutlineRegex.Replace(work, "(ps != 2 && ps != 4)");
            work = SlotFixOutlineRegex.Replace(work, "(ps == 2 || ps == 4)");
            work = NegatedSlotFixColorRegex.Replace(work, "(ps != 1 && ps != 3)");
            work = SlotFixColorRegex.Replace(work, "(ps == 1 || ps == 3)");
        }

        // 3. Rewrite DX11 `DRAW_TYPE == 2 || DRAW_TYPE == 4` skinned-draw guards ONLY in 3D PS/IB CommandLists without sibling DRAW_TYPE branches.
        // Never fold `DRAW_TYPE` inside `[TextureOverride*Blend]` sections (`if DRAW_TYPE == 2 || DRAW_TYPE == 4 ... elif DRAW_TYPE == 1`)!
        if (foldSkinnedDrawTypeToTrue && work.Contains("DRAW_TYPE", StringComparison.OrdinalIgnoreCase))
        {
            work = DrawTypeSkinnedClauseRegex.Replace(work, "1");
            work = Regex.Replace(work, @"\bDRAW_TYPE\s*==\s*[24]\b", "1", RegexOptions.IgnoreCase);
        }

        // 4. Neutralize DX11 GBuffer MRT probes in 3D draw overrides (`o3 !== null`, `vs != 8940.22`)
        // while preserving live `ps-t7/t8->array` probes (normalized to lowercase for d3d12.dll's case-sensitive evaluator)
        // so 7-slot Character Screen vs 8-slot Combat/Overworld censor-shifted MaterialMap/LightMap layouts remain accurate.
        if (neutralize3dGbufferPassProbes)
        {
            work = Regex.Replace(work, @"\bvs\s*!==?\s*[0-9]+\.[0-9]+\b", "1", RegexOptions.IgnoreCase);
            work = Regex.Replace(work, @"\bvs\s*===\?\s*[0-9]+\.[0-9]+\b", "0", RegexOptions.IgnoreCase);
            work = Regex.Replace(work, @"\bo[0-7D]\s*!==?\s*null\b", "1", RegexOptions.IgnoreCase);
            work = Regex.Replace(work, @"\bo[0-7D]\s*===\?\s*null\b", "0", RegexOptions.IgnoreCase);
            work = Regex.Replace(work, @"\bps-t\d+\s*!==?\s*null\b", "1", RegexOptions.IgnoreCase);
            work = Regex.Replace(work, @"\bps-t\d+\s*===\?\s*null\b", "0", RegexOptions.IgnoreCase);
            work = Regex.Replace(work, @"\bps-t[346]->Width\s*==\s*4096\b", "1", RegexOptions.IgnoreCase);
        }

        // Normalize resource property names (`->Array`, `->Width`, `->Height`, `->Depth`, `->Format`) to lowercase
        // because d3d12.dll's FuzzyNumericMatch matches lowercase field tokens (`wcsncmp(..., L"array", 5)`).
        work = Regex.Replace(
            work,
            @"->(Array|Width|Height|Depth|Format)\b",
            m => "->" + m.Groups[1].Value.ToLowerInvariant(),
            RegexOptions.IgnoreCase);

        // Simplify trivial boolean identities (`1 && X`, `X && 1`, `0 || X`, `X || 0`).
        work = SimplifyBooleanTrivialities(work);
        return work;
    }

    private static string SimplifyBooleanTrivialities(string expr)
    {
        var cur = expr.Trim();
        string prev;
        do
        {
            prev = cur;
            cur = Regex.Replace(cur, @"^\(\s*1\s*\)$", "1");
            cur = Regex.Replace(cur, @"^\(\s*0\s*\)$", "0");
            cur = Regex.Replace(cur, @"(?:^|(?<=\())\s*1\s*&&\s*", string.Empty);
            cur = Regex.Replace(cur, @"\s*&&\s*1(?=\s*(?:$|\)))", string.Empty);
            cur = Regex.Replace(cur, @"(?:^|(?<=\())\s*0\s*\|\|\s*", string.Empty);
            cur = Regex.Replace(cur, @"\s*\|\|\s*0(?=\s*(?:$|\)))", string.Empty);
        }
        while (!string.Equals(cur, prev, StringComparison.Ordinal));

        return string.IsNullOrWhiteSpace(cur) ? "1" : cur;
    }
}
