using System.Text;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Contracts;
using ProjectBunny.Core.Services.ConverterV4.Graph;

namespace ProjectBunny.Core.Services.ConverterV4.Emit;

/// <summary>
/// Phase 4 pure deterministic thin backend emitter producing <c>port_v2.ini</c> directly from
/// <see cref="V4CompiledPlan"/>, <see cref="V4PreSkinEmitter"/>, <see cref="LoweredDrawOpPrinter"/>,
/// and <see cref="V4AssetManifest"/>. Zero calls to <c>V3ScheduleEmitter.EmitPackage</c> and zero
/// post-emission regex chain/bake/resource surgery.
/// </summary>
internal static class V4DrawEmitter
{
    private static readonly Regex ZzmiRhsSlotRegex = new(
        @"(?<![A-Za-z0-9_\\])Resource\\ZZMI\\(Diffuse|NormalMap|LightMap|MaterialMap|GlowMap)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VarTokenRegex = new(
        @"(?<![\\A-Za-z0-9_.])\$[A-Za-z_][A-Za-z0-9_]*",
        RegexOptions.Compiled);

    /// <summary>
    /// Standard engine fullscreen post-process / blit passes share a generic 4-vertex, 6-index unit quad IB
    /// (e.g. Sunna's Tamagotchi screen IB <c>7070e9fb</c>, <c>firstIndex=0, indexCount=6, originalVertexCount=4</c>).
    /// Emitting an IB-only PureTex or Skip override on such a quad IB intercepts fullscreen world blits
    /// whenever the character is active, freezing the character screen and turning the overworld black.
    /// </summary>
    internal static bool IsSharedUnitQuadRange(CharacterPartProfile part, PartDrawRange range) =>
        range.FirstIndex == 0
        && range.IndexCount == 6
        && (part.PreSkin is null || part.PreSkin.OriginalVertexCount <= 4);

    public static string Emit(
        V4CompiledPlan plan,
        V4AssetManifest assets,
        AutoConvertOptions options)
    {
        var meg = plan.Graph;
        var profile = plan.SelectedProfile;
        var skin = plan.SelectedSkin;
        var hasFaceOutlineFilter = skin.ShaderFilters?.Any(f => f.FilterIndex == 4) == true;

        var sharedIbHashesInSkin = skin.Parts
            .Where(p => !string.IsNullOrWhiteSpace(p.Dx12IbHash))
            .GroupBy(p => p.Dx12IbHash.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(p => p.PartId).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool UsesVb1Match(CharacterPartProfile part) =>
            !string.IsNullOrWhiteSpace(part.Dx12Vb1Hash)
            && sharedIbHashesInSkin.Contains(part.Dx12IbHash.ToLowerInvariant());

        string GetDrawMatchHash(CharacterPartProfile part) =>
            UsesVb1Match(part) ? part.Dx12Vb1Hash! : part.Dx12IbHash;

        void EmitDrawMatchHeaders(StringBuilder dst, CharacterPartProfile part, PartDrawRange? drawRange = null)
        {
            dst.AppendLine($"hash = {part.Dx12IbHash}");
            if (drawRange is { IndexCount: > 0 })
            {
                if (part.MatchViaVb != true)
                {
                    dst.AppendLine("match_indexed_draw = 1");
                }
                dst.AppendLine($"match_first_index = {drawRange.FirstIndex}");
                dst.AppendLine($"match_index_count = {drawRange.IndexCount}");
                dst.AppendLine($"match_instance_count = {Math.Max(1, drawRange.Instances)}");
            }
            else if (drawRange is not null)
            {
                dst.AppendLine($"match_first_index = {drawRange.FirstIndex}");
                dst.AppendLine($"match_instance_count = {Math.Max(1, drawRange.Instances)}");
            }
            if (UsesVb1Match(part))
            {
                dst.AppendLine($"match_vb1_hash = {part.Dx12Vb1Hash}");
            }
        }

        // Collect FlagOnly assignments by draw hash for inline propagation.
        var flagAssignmentsByDrawHash = plan.PureTexPlans
            .Where(p => p.Override.IsFlagOnly)
            .GroupBy(p => GetDrawMatchHash(p.TargetPart), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.SelectMany(p => Dx11ModFrontend.ExtractTopLevelFlagAssignments(p.Override.Body))
                      .Distinct(StringComparer.OrdinalIgnoreCase)
                      .ToList(),
                StringComparer.OrdinalIgnoreCase);
        var inlinedFlagDrawHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var preSkinByKey = plan.PreSkinPlans
            .Where(p => p.Assembly is not null)
            .GroupBy(p => p.Assembly!.PreSkinKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Assembly!, StringComparer.OrdinalIgnoreCase);

        var bodySb = new StringBuilder();

        // 1. `[Present]` sections (preserving multiple instances!).
        foreach (var presentSec in plan.PresentSections)
        {
            var pText = FormatSectionTrimmed(presentSec);
            if (!string.IsNullOrWhiteSpace(pText))
            {
                bodySb.AppendLine(pText);
                bodySb.AppendLine();
            }
        }

        // 2. `[Key*]` sections.
        var knownRunCallables = BuildValidRunTargets(plan);
        foreach (var keySec in plan.KeySections)
        {
            var hasUndefinedRun = DrawLoweringPass.EnumerateAllStmts(keySec.Statements)
                .OfType<IniRunStmt>()
                .Any(r => !IsKnownRunTarget(r.TargetSection, knownRunCallables));
            if (hasUndefinedRun) continue;

            bodySb.AppendLine(FormatSectionTrimmed(keySec));
            bodySb.AppendLine();
        }

        // 3. Standalone `[ShaderRegex_ArmDrawChain]` (only without shared pb_core.ini).
        if (!options.UseSharedCoreFallbackResources)
        {
            bodySb.AppendLine("[ShaderRegex_ArmDrawChain]");
            bodySb.AppendLine("shader_model = ps_6_0");
            bodySb.AppendLine("CheckTextureOverride = ib");
            bodySb.AppendLine();
        }

        // 4. V4 contract main color PS filters (`filter_index = 1`) before CharOutline.
        // When using shared pb_core.ini, globally managed filter_index 1..4 PS hashes live in pb_core.ini (SSOT)
        // so major game updates only refresh pb_core.ini once instead of re-converting every installed mod.
        var emittedFilterHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool ShouldEmitLocalPsFilter(string shaderHash, int filterIndex) =>
            !options.UseSharedCoreFallbackResources
            || !GlobalShaderCatalogService.Default.IsGloballyCoveredPixelShader(shaderHash, filterIndex);

        if (meg.RequiresCharColorFilterIndex1)
        {
            foreach (var contract in ZzzShaderContractCatalog.CharacterMainColorShaders)
            {
                if (!ShouldEmitLocalPsFilter(contract.ShaderHash, contract.FilterIndex)) continue;
                if (!emittedFilterHashes.Add(contract.ShaderHash)) continue;
                bodySb.AppendLine($"[{contract.SectionName}]");
                bodySb.AppendLine($"hash = {contract.ShaderHash}");
                bodySb.AppendLine("allow_duplicate_hash = true");
                bodySb.AppendLine($"filter_index = {contract.FilterIndex}");
                bodySb.AppendLine();
            }
        }

        // 5. Character Outline PS filters (Character Menu + Overworld opaque/translucent -> filter_index = 2).
        foreach (var contract in ZzzShaderContractCatalog.CharacterOutlineShaders)
        {
            if (!ShouldEmitLocalPsFilter(contract.ShaderHash, contract.FilterIndex)) continue;
            if (!emittedFilterHashes.Add(contract.ShaderHash)) continue;
            bodySb.AppendLine($"[{contract.SectionName}]");
            bodySb.AppendLine($"hash = {contract.ShaderHash}");
            bodySb.AppendLine("allow_duplicate_hash = true");
            bodySb.AppendLine($"filter_index = {contract.FilterIndex}");
            bodySb.AppendLine();
        }

        // 6. Face ShaderFilters (+ overworld Face color PS hashes).
        var hasFaceMatchedDraw = plan.DrawPlans.Any(dp =>
            !dp.SourceDraw.IsNullIb && dp.TargetPart.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase));
        if ((plan.PureTexPlans.Count > 0 || hasFaceMatchedDraw) && skin.ShaderFilters is { Count: > 0 })
        {
            foreach (var sf in skin.ShaderFilters)
            {
                if (!ShouldEmitLocalPsFilter(sf.ShaderHash, sf.FilterIndex)) continue;
                if (!emittedFilterHashes.Add(sf.ShaderHash)) continue;
                bodySb.AppendLine($"[{sf.Name}]");
                bodySb.AppendLine($"hash = {sf.ShaderHash}");
                bodySb.AppendLine("allow_duplicate_hash = true");
                bodySb.AppendLine($"filter_index = {sf.FilterIndex}");
                bodySb.AppendLine();
            }

            if (skin.ShaderFilters.Any(sf => sf.FilterIndex == 3))
            {
                foreach (var ow in ZzzShaderContractCatalog.OverworldFaceColorShaders)
                {
                    if (!ShouldEmitLocalPsFilter(ow.ShaderHash, ow.FilterIndex)) continue;
                    if (!emittedFilterHashes.Add(ow.ShaderHash)) continue;
                    bodySb.AppendLine($"[{ow.SectionName}]");
                    bodySb.AppendLine($"hash = {ow.ShaderHash}");
                    bodySb.AppendLine("allow_duplicate_hash = true");
                    bodySb.AppendLine($"filter_index = {ow.FilterIndex}");
                    bodySb.AppendLine();
                }
            }
        }

        // 6b. Part-scoped DX12 PS overrides/filters for VFX skip parts:
        // - When `MatchViaVb == true` (dynamic particle ring buffers whose VB0/IB hashes resize dynamically at runtime),
        //   emit direct `[ShaderOverride_V4_PartPs_<Part>]` (`if $pb_active == 1 && index_count == N / handling = skip`)
        //   so the skip never misses due to ring-buffer growth or `frame_number` Present-thread straddling.
        // - Otherwise (`MatchViaVb != true`), emit a `filter_index` ShaderOverride and guard the IB TextureOverride on `ps == fi`.
        var partPsFilterByPartId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var directPsSkipHandledPartIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextPartPsFilterIndex = 8901;
        var skipPartsWithPs = plan.DrawPlans
            .Where(dp => (dp.GeometryMerge?.DrawKind ?? CompiledDrawKind.StandardGeometry) is CompiledDrawKind.SkipOnlyRangeDraw or CompiledDrawKind.NullIbSkip
                         && !string.IsNullOrWhiteSpace(dp.TargetPart.Dx12PsHash))
            .Select(dp => dp.TargetPart)
            .Concat(plan.PureTexPlans
                .Where(p => p.Override.IsSkipOnly && !string.IsNullOrWhiteSpace(p.TargetPart.Dx12PsHash))
                .Select(p => p.TargetPart));
        foreach (var skipPart in skipPartsWithPs)
        {
            if (partPsFilterByPartId.ContainsKey(skipPart.PartId) || directPsSkipHandledPartIds.Contains(skipPart.PartId))
            {
                continue;
            }

            var psHashes = skipPart.Dx12PsHash!
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (psHashes.Length == 0) continue;

            if (skipPart.MatchViaVb == true)
            {
                directPsSkipHandledPartIds.Add(skipPart.PartId);
                var idxCounts = plan.DrawPlans
                    .Where(dp => dp.TargetPart.PartId.Equals(skipPart.PartId, StringComparison.OrdinalIgnoreCase)
                                 && dp.TargetRange.IndexCount > 0)
                    .Select(dp => dp.TargetRange.IndexCount)
                    .Concat(skipPart.Ranges.Where(r => r.IndexCount > 0).Select(r => r.IndexCount))
                    .Distinct()
                    .OrderBy(c => c)
                    .ToList();

                var innerSkipLines = new List<string>();
                var hasUncondDirectSkip = false;
                foreach (var dp in plan.DrawPlans.Where(d =>
                             d.TargetPart.PartId.Equals(skipPart.PartId, StringComparison.OrdinalIgnoreCase)
                             && (d.GeometryMerge?.DrawKind ?? CompiledDrawKind.StandardGeometry) is CompiledDrawKind.SkipOnlyRangeDraw or CompiledDrawKind.NullIbSkip))
                {
                    var printed = dp.Operations is { Count: > 0 }
                        ? LoweredDrawOpPrinter.PrintOps(PresentAndControlFlowPass.OptimizeDrawOps(dp.Operations)).TrimEnd()
                        : "handling = skip";
                    if (string.IsNullOrWhiteSpace(printed)
                        || printed.Trim().Equals("handling = skip", StringComparison.OrdinalIgnoreCase)
                        || Regex.IsMatch(printed.Trim(), @"^if\s+1\s*\r?\n\s*handling\s*=\s*skip\s*\r?\nendif$", RegexOptions.IgnoreCase))
                    {
                        hasUncondDirectSkip = true;
                        break;
                    }
                    if (!innerSkipLines.Contains(printed, StringComparer.Ordinal))
                    {
                        innerSkipLines.Add(printed);
                    }
                }
                if (!hasUncondDirectSkip)
                {
                    foreach (var pt in plan.PureTexPlans.Where(p =>
                                 p.Override.IsSkipOnly
                                 && p.TargetPart.PartId.Equals(skipPart.PartId, StringComparison.OrdinalIgnoreCase)))
                    {
                        var printed = pt.Operations is { Count: > 0 }
                            ? LoweredDrawOpPrinter.PrintOps(PresentAndControlFlowPass.OptimizeDrawOps(pt.Operations)).TrimEnd()
                            : "handling = skip";
                        if (string.IsNullOrWhiteSpace(printed)
                            || printed.Trim().Equals("handling = skip", StringComparison.OrdinalIgnoreCase)
                            || Regex.IsMatch(printed.Trim(), @"^if\s+1\s*\r?\n\s*handling\s*=\s*skip\s*\r?\nendif$", RegexOptions.IgnoreCase))
                        {
                            hasUncondDirectSkip = true;
                            break;
                        }
                        if (!innerSkipLines.Contains(printed, StringComparer.Ordinal))
                        {
                            innerSkipLines.Add(printed);
                        }
                    }
                }

                var innerBody = hasUncondDirectSkip || innerSkipLines.Count == 0
                    ? "handling = skip"
                    : string.Join(Environment.NewLine, innerSkipLines);
                var countExpr = idxCounts.Count switch
                {
                    0 => null,
                    1 => $"index_count == {idxCounts[0]}",
                    _ => "(" + string.Join(" || ", idxCounts.Select(c => $"index_count == {c}")) + ")"
                };
                var outerCond = countExpr is not null
                    ? $"$pb_active == 1 && {countExpr}"
                    : "$pb_active == 1";

                var safePart = Regex.Replace(skipPart.PartId, @"[^A-Za-z0-9_]", "_");
                for (var hIdx = 0; hIdx < psHashes.Length; hIdx++)
                {
                    var psHash = psHashes[hIdx];
                    if (!emittedFilterHashes.Add($"directskip:{psHash}")) continue;
                    var secSuffix = psHashes.Length == 1 ? string.Empty : $"_{hIdx + 1}";
                    bodySb.AppendLine($"[ShaderOverride_V4_PartPs_{safePart}{secSuffix}]");
                    bodySb.AppendLine($"hash = {psHash}");
                    bodySb.AppendLine("allow_duplicate_hash = true");
                    bodySb.AppendLine($"if {outerCond}");
                    foreach (var rawLine in innerBody.Replace("\r\n", "\n").Split('\n'))
                    {
                        if (!string.IsNullOrWhiteSpace(rawLine))
                        {
                            bodySb.AppendLine($"    {rawLine}");
                        }
                    }
                    bodySb.AppendLine("endif");
                    bodySb.AppendLine();
                }
                continue;
            }

            var primaryPsHash = psHashes[0];
            while (skin.ShaderFilters?.Any(f => f.FilterIndex == nextPartPsFilterIndex) == true)
            {
                nextPartPsFilterIndex++;
            }
            var fi = nextPartPsFilterIndex++;
            partPsFilterByPartId[skipPart.PartId] = fi;
            for (var hIdx = 0; hIdx < psHashes.Length; hIdx++)
            {
                var psHash = psHashes[hIdx];
                if (!emittedFilterHashes.Add(psHash)) continue;
                var safePart = Regex.Replace(skipPart.PartId, @"[^A-Za-z0-9_]", "_");
                var secSuffix = psHashes.Length == 1 ? string.Empty : $"_{hIdx + 1}";
                bodySb.AppendLine($"[ShaderOverride_V4_PartPs_{safePart}{secSuffix}]");
                bodySb.AppendLine($"hash = {psHash}");
                bodySb.AppendLine("allow_duplicate_hash = true");
                bodySb.AppendLine($"filter_index = {fi}");
                bodySb.AppendLine();
            }
        }

        // 7. PreSkin plans, V4 advanced chains, multi-part skeleton assembly, hoisted bakes & standalone CS.
        V4PreSkinEmitter.Emit(plan, assets, bodySb);

        // 8. Build realDrawRangeKeys to avoid shadowing real draws with skip stubs.
        var realDrawRangeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dp in plan.DrawPlans)
        {
            var gmKind = dp.GeometryMerge?.DrawKind ?? CompiledDrawKind.StandardGeometry;
            if (gmKind is CompiledDrawKind.NullIbSkip
                or CompiledDrawKind.SkipOnlyPreSkinProducer
                or CompiledDrawKind.SkipOnlyRangeDraw
                or CompiledDrawKind.ReplacedPreSkinEmptySubpartSkip)
            {
                continue;
            }
            realDrawRangeKeys.Add($"{GetDrawMatchHash(dp.TargetPart)}:{dp.TargetRange.FirstIndex}:{dp.TargetRange.IndexCount}");
        }

        // Map hash-placeholder SkinnedOut names emitted by DrawLoweringPass to real PartId names.
        var dynamicVb0RenameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, realSkinnedOut) in plan.PreSkinKeyToSkinnedOutRes)
        {
            var safe = Regex.Replace(key, @"[^A-Za-z0-9_]", "_");
            dynamicVb0RenameMap[$"Resource_{safe}_SkinnedOut"] = realSkinnedOut;
        }

        var matCapSet = meg.MatCapArrayResourceNames;
        var emittedDrawRangeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Precompute RabbitFX cutout prepass wrappers for caller-PSO BLEND_FACTOR CustomShaders called from RFX hosts.
        var rfxBlendWrappers = new Dictionary<string, RfxBlendWrapperPlan>(StringComparer.OrdinalIgnoreCase);
        var rfxBlendRunRenameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var csName in plan.ReferencedBlendCustomShaders)
        {
            if (!plan.RfxCalledBlendCustomShaders.Contains(csName)) continue;
            if (!plan.BlendCustomShaderSections.TryGetValue(csName, out var csSec)) continue;
            string csBody;
            if (plan.LoweredHelperCommandLists.TryGetValue(csSec.Name, out var loweredCs))
            {
                var boundCs = BindOps(loweredCs, null, null, null, null, matCapSet, false);
                csBody = LoweredDrawOpPrinter.PrintOps(boundCs);
            }
            else
            {
                csBody = FormatSectionBodyTrimmed(csSec);
            }
            var sanitized = V3ScheduleEmitter.SanitizeCallerBlendCustomShader(csBody);
            if (TryBuildRfxBlendWrapper(csSec.Name, sanitized, out var wrapper))
            {
                rfxBlendWrappers[csSec.Name] = wrapper;
                rfxBlendRunRenameMap[csSec.Name] = wrapper.WrapperCmdListName;
            }
        }
        IReadOnlyDictionary<string, string>? activeRunRenameMap = rfxBlendRunRenameMap.Count > 0
            ? rfxBlendRunRenameMap
            : null;
        var emittedAlbedoOpticsShaders = new Dictionary<string, (V4AlbedoOpticsBinding Binding, string DrawLine, string CsName, bool Cutout)>(StringComparer.Ordinal);
        var albedoOpticsMap = plan.Graph.AlbedoOpticsByBakeResource;
        var diffuseWritingHelpers = BuildDiffuseWritingHelperSet(plan);
        var inlinePsSectionsByName = plan.Graph.EmittedInlinePsShaderSections
            .ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        var emittedInlineCutoutShaders = new Dictionary<string, IniSectionNode>(StringComparer.OrdinalIgnoreCase);

        // 9. Emit `[TextureOverride_{Part}_{Sub}_{idx}Draw]` sections.
        for (var i = 0; i < plan.DrawPlans.Count; i++)
        {
            var dp = plan.DrawPlans[i];
            var drawAssets = assets.DrawAssets[i];
            var drawIdx = drawAssets.DrawIndex;
            var part = dp.TargetPart;
            var range = dp.TargetRange;
            var drawHash = GetDrawMatchHash(part);
            var gm = dp.GeometryMerge;
            var drawKind = gm?.DrawKind ?? CompiledDrawKind.StandardGeometry;
            emittedDrawRangeKeys.Add($"{drawHash.ToLowerInvariant()}:{range.FirstIndex}:{range.IndexCount}");

            if (drawKind is CompiledDrawKind.NullIbSkip or CompiledDrawKind.SkipOnlyPreSkinProducer)
            {
                if (drawKind == CompiledDrawKind.NullIbSkip && directPsSkipHandledPartIds.Contains(part.PartId))
                {
                    continue;
                }
                var skipKey = $"{drawHash}:{range.FirstIndex}:{range.IndexCount}";
                if (realDrawRangeKeys.Contains(skipKey)) continue;

                bodySb.AppendLine($"[TextureOverride_{part.PartId}_{range.SubpartName}_{drawIdx}Draw]");
                EmitDrawMatchHeaders(bodySb, part, range);
                if (!string.IsNullOrWhiteSpace(part.PreSkin?.T0PositionHash)
                    && preSkinByKey.TryGetValue(part.PreSkin.T0PositionHash.ToLowerInvariant(), out var nullSkipPsAsm)
                    && !string.IsNullOrWhiteSpace(nullSkipPsAsm.SkinnedOutResName))
                {
                    bodySb.AppendLine($"match_preskin_output = {nullSkipPsAsm.SkinnedOutResName}");
                }
                if (partPsFilterByPartId.TryGetValue(part.PartId, out var nullSkipPsFi))
                {
                    bodySb.AppendLine($"if ps == {nullSkipPsFi}");
                    bodySb.AppendLine("    handling = skip");
                    bodySb.AppendLine("endif");
                }
                else
                {
                    bodySb.AppendLine("handling = skip");
                }

                var skipFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (flagAssignmentsByDrawHash.TryGetValue(drawHash, out var extraSkipFlags))
                {
                    inlinedFlagDrawHashes.Add(drawHash);
                    foreach (var fl in extraSkipFlags)
                    {
                        var vn = fl.Split('=')[0].Trim();
                        if (skipFlags.Add(vn)) bodySb.AppendLine(fl);
                    }
                }
                if (drawKind == CompiledDrawKind.SkipOnlyPreSkinProducer)
                {
                    if (dp.VbGroup is not null)
                    {
                        foreach (var a in dp.VbGroup.ActiveFlags)
                        {
                            var vn = a.Split('=')[0].Trim();
                            if (skipFlags.Add(vn)) bodySb.AppendLine(a);
                        }
                    }
                    foreach (var flag in plan.LegacyMatch.ActiveFlagsToInject)
                    {
                        if (skipFlags.Add(flag)) bodySb.AppendLine($"{flag} = 1");
                    }
                }
                bodySb.AppendLine();
                continue;
            }

            // Emit materialized resource/merge CS sections required before this draw.
            EmitMaterializedDrawResources(drawAssets, bodySb);

            if (drawKind is CompiledDrawKind.ReplacedPreSkinEmptySubpartSkip or CompiledDrawKind.SkipOnlyRangeDraw)
            {
                if (drawKind == CompiledDrawKind.SkipOnlyRangeDraw && directPsSkipHandledPartIds.Contains(part.PartId))
                {
                    continue;
                }
                var skipKey = $"{drawHash}:{range.FirstIndex}:{range.IndexCount}";
                if (realDrawRangeKeys.Contains(skipKey)) continue;

                bodySb.AppendLine($"[TextureOverride_{part.PartId}_{range.SubpartName}_{drawIdx}Draw]");
                EmitDrawMatchHeaders(bodySb, part, range);
                if (!string.IsNullOrWhiteSpace(part.PreSkin?.T0PositionHash)
                    && preSkinByKey.TryGetValue(part.PreSkin.T0PositionHash.ToLowerInvariant(), out var rangeSkipPsAsm)
                    && !string.IsNullOrWhiteSpace(rangeSkipPsAsm.SkinnedOutResName))
                {
                    bodySb.AppendLine($"match_preskin_output = {rangeSkipPsAsm.SkinnedOutResName}");
                }

                var conditionalSkipBody = drawKind == CompiledDrawKind.SkipOnlyRangeDraw
                    && dp.Operations is { Count: > 0 }
                    && DrawLoweringPass.EnumerateAllOps(dp.Operations).Any(op =>
                        op is AssignOp a
                        && a.Target.Trim().Equals("handling", StringComparison.OrdinalIgnoreCase)
                        && a.ValueExpr.Trim().Equals("skip", StringComparison.OrdinalIgnoreCase))
                    ? LoweredDrawOpPrinter.PrintOps(dp.Operations).TrimEnd()
                    : null;

                if (!string.IsNullOrWhiteSpace(conditionalSkipBody)
                    && part.MatchViaVb != true
                    && (plan.PbActiveSynthesized || plan.OffscreenBakePlans.Count > 0))
                {
                    bodySb.AppendLine("$pb_active = 1");
                }

                var skipFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (dp.VbGroup is not null)
                {
                    foreach (var a in dp.VbGroup.ActiveFlags)
                    {
                        var vn = a.Split('=')[0].Trim();
                        if (skipFlags.Add(vn)) bodySb.AppendLine(a);
                    }
                }
                foreach (var flag in plan.LegacyMatch.ActiveFlagsToInject)
                {
                    if (skipFlags.Add(flag)) bodySb.AppendLine($"{flag} = 1");
                }
                if (flagAssignmentsByDrawHash.TryGetValue(drawHash, out var extraFlags))
                {
                    inlinedFlagDrawHashes.Add(drawHash);
                    foreach (var fl in extraFlags)
                    {
                        var vn = fl.Split('=')[0].Trim();
                        if (skipFlags.Add(vn)) bodySb.AppendLine(fl);
                    }
                }

                var effectiveRangeSkipBody = string.IsNullOrWhiteSpace(conditionalSkipBody)
                    ? "handling = skip"
                    : conditionalSkipBody;
                if (partPsFilterByPartId.TryGetValue(part.PartId, out var rangePsFi))
                {
                    bodySb.AppendLine($"if ps == {rangePsFi}");
                    foreach (var rawLine in effectiveRangeSkipBody.Replace("\r\n", "\n").Split('\n'))
                    {
                        if (!string.IsNullOrWhiteSpace(rawLine))
                        {
                            bodySb.AppendLine($"    {rawLine}");
                        }
                    }
                    bodySb.AppendLine("endif");
                }
                else
                {
                    bodySb.AppendLine(effectiveRangeSkipBody);
                }
                bodySb.AppendLine();
                continue;
            }

            var isPureTexRangeDraw = drawKind == CompiledDrawKind.PureTextureRangeDraw;
            var isConditionalGeomDraw = drawKind == CompiledDrawKind.ConditionalGeometryDraw;

            bodySb.AppendLine($"[TextureOverride_{part.PartId}_{range.SubpartName}_{drawIdx}Draw]");
            EmitDrawMatchHeaders(bodySb, part, range);
            if ((!isPureTexRangeDraw || range.IndexCount > 0) && !isConditionalGeomDraw)
            {
                bodySb.AppendLine("handling = skip");
            }

            if (plan.PureTexSkinActiveGuarded)
            {
                bodySb.AppendLine("$pb_skin_seen = 1");
                bodySb.AppendLine("$pb_skin_active = 1");
            }
            if (plan.PbActiveSynthesized || plan.OffscreenBakePlans.Count > 0)
            {
                bodySb.AppendLine("$pb_active = 1");
            }

            var emittedFlagVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (dp.VbGroup is not null)
            {
                foreach (var a in dp.VbGroup.ActiveFlags)
                {
                    var vn = a.Split('=')[0].Trim();
                    if (emittedFlagVars.Add(vn)) bodySb.AppendLine(a);
                }
            }
            foreach (var flag in plan.LegacyMatch.ActiveFlagsToInject)
            {
                if (emittedFlagVars.Add(flag)) bodySb.AppendLine($"{flag} = 1");
            }
            if (flagAssignmentsByDrawHash.TryGetValue(drawHash, out var inlinedDrawFlags))
            {
                inlinedFlagDrawHashes.Add(drawHash);
                foreach (var fl in inlinedDrawFlags)
                {
                    var vn = fl.Split('=')[0].Trim();
                    if (emittedFlagVars.Add(vn)) bodySb.AppendLine(fl);
                }
            }

            IReadOnlyList<LoweredDrawOp>? conditionalPrependedOps = null;
            if (drawAssets.So0Merge is { } so0)
            {
                foreach (var step in so0.Steps)
                {
                    bodySb.AppendLine($"run = {step.ShaderName}");
                }
                bodySb.AppendLine($"vb0 = {so0.FinalOutResName}");
                bodySb.AppendLine($"vb1 = {so0.MergedTexcoordResName}");
                if (plan.NeedsCurrentVb1Tracker) bodySb.AppendLine($"Resource_V4_CurVb1 = ref {so0.MergedTexcoordResName}");
                bodySb.AppendLine($"vb2 = {so0.MergedBlendResName}");
                bodySb.AppendLine($"vb3 = {so0.FinalOutResName}");
                bodySb.AppendLine($"ib = {so0.MergedIndexResName}");
                if (plan.NeedsCurrentIbTracker) bodySb.AppendLine($"Resource_V4_CurIb = ref {so0.MergedIndexResName}");
            }
            else if (!isPureTexRangeDraw
                     && part.PreSkin is not null
                     && preSkinByKey.TryGetValue(part.PreSkin.T0PositionHash.ToLowerInvariant(), out var psAsm))
            {
                var trackedTexcoordBlock = !string.IsNullOrEmpty(psAsm.TexcoordBlock) && plan.NeedsCurrentVb1Tracker
                    ? InjectVb1TrackerIntoTexcoordBlock(psAsm.TexcoordBlock)
                    : psAsm.TexcoordBlock;
                if (isConditionalGeomDraw)
                {
                    var prep = new List<LoweredDrawOp> { new AssignOp(LoweredDrawPhase.Normal, "handling", "skip") };
                    if (!string.IsNullOrEmpty(trackedTexcoordBlock)) prep.Add(new RawPassthroughOp(trackedTexcoordBlock));
                    if (!string.IsNullOrEmpty(psAsm.BlendBlock)) prep.Add(new RawPassthroughOp(psAsm.BlendBlock));
                    conditionalPrependedOps = prep;
                }
                else
                {
                    // NEVER emit explicit `vb0 = ref *_SkinnedOut` for normal PreSkin draws!
                    if (!string.IsNullOrEmpty(trackedTexcoordBlock)) bodySb.AppendLine(trackedTexcoordBlock);
                    if (!string.IsNullOrEmpty(psAsm.BlendBlock)) bodySb.AppendLine(psAsm.BlendBlock);
                }
            }

            if (drawAssets.MergedMultiIb is { } mergedIb)
            {
                bodySb.AppendLine($"ib = {mergedIb.OutputResName}");
                if (plan.NeedsCurrentIbTracker) bodySb.AppendLine($"Resource_V4_CurIb = ref {mergedIb.OutputResName}");
            }
            else if (drawAssets.So0Merge is null
                     && !isConditionalGeomDraw
                     && drawAssets.IndividualIbs.Count == 1
                     && !HasIbAssignInPrimaryOps(dp.Operations))
            {
                bodySb.AppendLine($"ib = {drawAssets.IndividualIbs[0].OutputResName}");
                if (plan.NeedsCurrentIbTracker) bodySb.AppendLine($"Resource_V4_CurIb = ref {drawAssets.IndividualIbs[0].OutputResName}");
            }

            // Build combined resource binding substitution map (typed, ZERO regex!).
            var ibRenameMap = new Dictionary<string, string>(drawAssets.IbRenameMap, StringComparer.OrdinalIgnoreCase);
            Dictionary<int, MaterializedBorrowedAssets>? borrowedByIndex = drawAssets.BorrowedDraws.Count > 0
                ? drawAssets.BorrowedDraws.ToDictionary(b => b.BorrowIndex)
                : null;
            var vbRenameMap = new Dictionary<string, string>(dynamicVb0RenameMap, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in drawAssets.Vb1RenameMap) vbRenameMap[kv.Key] = kv.Value;
            foreach (var kv in assets.AllKnownVb2RenameMap) vbRenameMap.TryAdd(kv.Key, kv.Value);

            var boundOps = BindOps(
                dp.Operations,
                ibRenameMap,
                vbRenameMap,
                drawAssets.SingleIbDrawRemap,
                conditionalPrependedOps,
                matCapSet,
                isConditionalGeomDraw,
                plan.NeedsCurrentIbTracker,
                plan.NeedsCurrentVb1Tracker,
                borrowedByIndex,
                activeRunRenameMap);

            if (drawAssets.SingleIbDrawRemap is not null)
            {
                boundOps = PresentAndControlFlowPass.OptimizeDrawOps(boundOps);
            }
            if (albedoOpticsMap.Count > 0)
            {
                boundOps = RewriteOpsForAlbedoOptics(boundOps, albedoOpticsMap, diffuseWritingHelpers, emittedAlbedoOpticsShaders);
            }
            if (inlinePsSectionsByName.Count > 0)
            {
                boundOps = RewriteOpsForInlinePsRabbitFx(boundOps, inlinePsSectionsByName, emittedInlineCutoutShaders);
            }

            var skipLightMap = range.SkipPbSlots is { Count: > 0 }
                && range.SkipPbSlots.Any(s => s.Equals("LightMap", StringComparison.OrdinalIgnoreCase));
            var opsText = LoweredDrawOpPrinter.PrintOps(boundOps);
            if (!string.IsNullOrWhiteSpace(opsText))
            {
                if (skipLightMap)
                {
                    bodySb.AppendLine($"{Dx12ModService.SharedSkipLightMapVarName} = 1");
                }
                bodySb.AppendLine(opsText);
                if (skipLightMap)
                {
                    bodySb.AppendLine($"{Dx12ModService.SharedSkipLightMapVarName} = 0");
                }
            }
            bodySb.AppendLine();
        }

        // 10. Standalone `Skip` PureTex overrides (unconditional or conditional `if $var == 1 / handling = skip / endif`).
        // Group by (drawHash, PartId) so multiple sub-INIs targeting the same part (e.g. main INI + standalone hair INI
        // both conditionally skipping FaceShadow) are merged into one section instead of dropping the 2nd override.
        // For non-PreSkin Skip/PureTex parts that still have PreSkin metadata in the character profile (e.g. FaceShadow,
        // Face), emit a lightweight tag-only PreSkin observer and bind `match_preskin_output` so metadata-only DX12 IB
        // hashes shared with same-index-count NPCs or other characters never collide (KB-091).
        var donorOnlyPreSkinT0Keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (plan.ZzmiMergedSkeletonPlan is { } zzmiMsPlan)
        {
            foreach (var d in zzmiMsPlan.Donors)
            {
                if (d.IsDonorOnlyWithoutMeshReplace
                    && d.DonorOnlyStubSkinnedOutName is not null
                    && !string.IsNullOrWhiteSpace(d.TargetPart.PreSkin?.T0PositionHash))
                {
                    donorOnlyPreSkinT0Keys.Add(d.TargetPart.PreSkin!.T0PositionHash.ToLowerInvariant());
                }
            }
        }
        var tagOnlyPreSkinResByPartKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? EnsureTagOnlyPreSkinResource(CharacterPartProfile part)
        {
            if (part.MatchViaVb == true) return null;
            if (part.PreSkin is not { } ps
                || string.IsNullOrWhiteSpace(ps.CsHash)
                || string.IsNullOrWhiteSpace(ps.T0PositionHash))
            {
                return null;
            }
            var t0Lower = ps.T0PositionHash.ToLowerInvariant();
            if (preSkinByKey.ContainsKey(t0Lower) || donorOnlyPreSkinT0Keys.Contains(t0Lower)) return null;

            var partKey = $"{part.PartId.ToLowerInvariant()}|{t0Lower}";
            if (tagOnlyPreSkinResByPartKey.TryGetValue(partKey, out var existingRes))
            {
                return existingRes;
            }

            var safeId = Regex.Replace(part.PartId, @"[^A-Za-z0-9_]", string.Empty);
            if (string.IsNullOrEmpty(safeId))
            {
                safeId = $"Part_{t0Lower}";
            }
            var tagResName = $"Resource_{safeId}_PreSkinTag";
            var effectiveCsHash = GlobalShaderCatalogService.Default.ResolveLatestSkinningCsHash(ps.CsHash);
            bodySb.AppendLine($"[{tagResName}]");
            bodySb.AppendLine();
            bodySb.AppendLine($"[TextureOverride_PreSkinTag_{safeId}]");
            bodySb.AppendLine($"hash = {ps.T0PositionHash}");
            bodySb.AppendLine($"cs_hash = {effectiveCsHash}");
            bodySb.AppendLine($"match_cs_t0_hash = {ps.T0PositionHash}");
            if (!string.IsNullOrWhiteSpace(ps.T1BlendHash))
            {
                bodySb.AppendLine($"match_cs_t1_hash = {ps.T1BlendHash}");
            }
            if (ps.BoneCount is > 0)
            {
                bodySb.AppendLine($"match_cs_bone_count = {ps.BoneCount.Value}");
            }
            bodySb.AppendLine($"cs_palette_srv_slot = {ps.PaletteSrvSlot}");
            bodySb.AppendLine($"cs_preskin_output_resource = {tagResName}");
            bodySb.AppendLine();

            tagOnlyPreSkinResByPartKey[partKey] = tagResName;
            return tagResName;
        }

        var ptIdx = 0;
        foreach (var skipGroup in plan.PureTexPlans
                     .Where(p => p.Override.IsSkipOnly && !directPsSkipHandledPartIds.Contains(p.TargetPart.PartId))
                     .GroupBy(p => $"{GetDrawMatchHash(p.TargetPart).ToLowerInvariant()}|{p.TargetPart.PartId.ToLowerInvariant()}", StringComparer.OrdinalIgnoreCase))
        {
            ptIdx++;
            var firstPt = skipGroup.First();
            var drawHash = GetDrawMatchHash(firstPt.TargetPart);
            var skipTagRes = EnsureTagOnlyPreSkinResource(firstPt.TargetPart);
            var skipBodies = new List<string>();
            var hasUnconditionalSkip = false;
            foreach (var pt in skipGroup)
            {
                var sbPart = pt.Operations is { Count: > 0 }
                    ? LoweredDrawOpPrinter.PrintOps(pt.Operations).TrimEnd()
                    : "handling = skip";
                if (string.IsNullOrWhiteSpace(sbPart)
                    || string.Equals(sbPart.Trim(), "handling = skip", StringComparison.OrdinalIgnoreCase))
                {
                    hasUnconditionalSkip = true;
                    break;
                }
                if (!skipBodies.Contains(sbPart, StringComparer.Ordinal))
                {
                    skipBodies.Add(sbPart);
                }
            }
            var skipBody = hasUnconditionalSkip || skipBodies.Count == 0
                ? "handling = skip"
                : string.Join(Environment.NewLine, skipBodies);

            if (partPsFilterByPartId.TryGetValue(firstPt.TargetPart.PartId, out var partPsFi))
            {
                var wrappedSb = new StringBuilder();
                wrappedSb.AppendLine($"if ps == {partPsFi}");
                foreach (var rawLine in skipBody.Replace("\r\n", "\n").Split('\n'))
                {
                    if (!string.IsNullOrWhiteSpace(rawLine))
                    {
                        wrappedSb.AppendLine($"    {rawLine}");
                    }
                }
                wrappedSb.Append("endif");
                skipBody = wrappedSb.ToString();
            }

            var skipRanges = firstPt.TargetPart.Ranges
                .Where(r => r.IndexCount > 0 && !emittedDrawRangeKeys.Contains($"{drawHash.ToLowerInvariant()}:{r.FirstIndex}:{r.IndexCount}"))
                .ToList();
            if (skipRanges.Count > 0)
            {
                for (var rIdx = 0; rIdx < skipRanges.Count; rIdx++)
                {
                    var rng = skipRanges[rIdx];
                    if (IsSharedUnitQuadRange(firstPt.TargetPart, rng))
                    {
                        bodySb.AppendLine($"; [V4 Guard] Skipped shared unit-quad IB {drawHash} (firstIndex=0, indexCount=6) for {firstPt.TargetPart.PartId} to prevent fullscreen post-process collision.");
                        bodySb.AppendLine();
                        continue;
                    }
                    emittedDrawRangeKeys.Add($"{drawHash.ToLowerInvariant()}:{rng.FirstIndex}:{rng.IndexCount}");
                    var rangeSuffix = skipRanges.Count == 1 ? string.Empty : $"_r{rIdx}";
                    bodySb.AppendLine($"[TextureOverride_{firstPt.TargetPart.PartId}_Skip_{ptIdx}{rangeSuffix}]");
                    EmitDrawMatchHeaders(bodySb, firstPt.TargetPart, rng);
                    if (!string.IsNullOrEmpty(skipTagRes))
                    {
                        bodySb.AppendLine($"match_preskin_output = {skipTagRes}");
                    }
                    if (firstPt.TargetPart.MatchViaVb != true
                        && (plan.PbActiveSynthesized || plan.OffscreenBakePlans.Count > 0))
                    {
                        bodySb.AppendLine("$pb_active = 1");
                    }
                    bodySb.AppendLine(skipBody);
                    bodySb.AppendLine();
                }
            }
            else if (!firstPt.TargetPart.Ranges.Any(r => r.IndexCount > 0))
            {
                bodySb.AppendLine($"[TextureOverride_{firstPt.TargetPart.PartId}_Skip_{ptIdx}]");
                EmitDrawMatchHeaders(bodySb, firstPt.TargetPart);
                if (!string.IsNullOrEmpty(skipTagRes))
                {
                    bodySb.AppendLine($"match_preskin_output = {skipTagRes}");
                }
                if (firstPt.TargetPart.MatchViaVb != true
                    && (plan.PbActiveSynthesized || plan.OffscreenBakePlans.Count > 0))
                {
                    bodySb.AppendLine("$pb_active = 1");
                }
                bodySb.AppendLine(skipBody);
                bodySb.AppendLine();
            }
        }

        // 11. `UncoveredSubpart` sections (`_UncoveredSkip` / `_VanillaSubpart`).
        foreach (var unc in plan.UncoveredSubpartPlans)
        {
            var drawHash = GetDrawMatchHash(unc.Part);
            var rangeKey = $"{drawHash.ToLowerInvariant()}:{unc.Range.FirstIndex}:{unc.Range.IndexCount}";
            if (!emittedDrawRangeKeys.Add(rangeKey)) continue;
            var safeSub = Regex.Replace(unc.Range.SubpartName ?? $"R{unc.Range.FirstIndex}", @"[^A-Za-z0-9_]", "_");
            if (unc.PreserveVanillaSubpart && preSkinByKey.TryGetValue(unc.PreSkinKey, out var psAsm))
            {
                bodySb.AppendLine($"[TextureOverride_{unc.Part.PartId}_{safeSub}_VanillaSubpart]");
                EmitDrawMatchHeaders(bodySb, unc.Part, unc.Range);
                foreach (var flag in plan.LegacyMatch.ActiveFlagsToInject)
                {
                    bodySb.AppendLine($"{flag} = 1");
                }
                if (!string.IsNullOrEmpty(psAsm.TexcoordBlock)) bodySb.AppendLine(psAsm.TexcoordBlock);
                if (!string.IsNullOrEmpty(psAsm.BlendBlock)) bodySb.AppendLine(psAsm.BlendBlock);
                bodySb.AppendLine();
            }
            else
            {
                if (IsSharedUnitQuadRange(unc.Part, unc.Range))
                {
                    bodySb.AppendLine($"; [V4 Guard] Skipped uncovered unit-quad IB {drawHash} (firstIndex=0, indexCount=6) for {unc.Part.PartId} to prevent fullscreen post-process collision.");
                    bodySb.AppendLine();
                    continue;
                }
                bodySb.AppendLine($"[TextureOverride_{unc.Part.PartId}_{safeSub}_UncoveredSkip]");
                EmitDrawMatchHeaders(bodySb, unc.Part, unc.Range);
                bodySb.AppendLine("handling = skip");
                bodySb.AppendLine();
            }
        }

        // 12. Grouped non-skip `PureTex` overrides.
        foreach (var partGroup in plan.PureTexPlans
                     .Where(p => !p.Override.IsSkipOnly && !p.Override.IsFlagOnly)
                     .GroupBy(p => GetDrawMatchHash(p.TargetPart), StringComparer.OrdinalIgnoreCase))
        {
            ptIdx++;
            var first = partGroup.First();
            var part = first.TargetPart;
            var drawHash = GetDrawMatchHash(part);
            var seenSlotKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenTopLines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var combinedOps = new List<LoweredDrawOp>();
            var allowDup = false;
            var needsSkinActiveGuard = false;
            V4SalvagedPsEpiloguePlan? epiloguePlan = null;

            foreach (var pt in partGroup)
            {
                if (pt.AllowDuplicateHash) allowDup = true;
                if (pt.NeedsSkinActiveGuard) needsSkinActiveGuard = true;
                if (epiloguePlan is null)
                {
                    var secLookup = pt.SourceSection?.Name ?? pt.Override.SectionName;
                    if (!string.IsNullOrWhiteSpace(secLookup)
                        && plan.Graph.SalvagedPsEpilogueByOverrideSection.TryGetValue(secLookup, out var foundEpilogue))
                    {
                        epiloguePlan = foundEpilogue;
                    }
                }
                if (pt.Operations is not { Count: > 0 }) continue;
                var slotKey = pt.TargetSlot ?? $"raw:{pt.Override.SectionName}";
                if (!string.IsNullOrWhiteSpace(pt.TargetSlot) && !seenSlotKeys.Add(slotKey)) continue;

                // Unwrap outer `$pb_skin_active == 1` guard from individual PureTex ops so V4DrawEmitter
                // wraps the ENTIRE emitted PureTex body (including `ps != 2` / `ps == 3` AND `drawindexed`)
                // in a single top-level `if $pb_skin_active == 1 ... endif` (matching baseline parity).
                var opsToAdd = pt.Operations;
                if (pt.NeedsSkinActiveGuard
                    && opsToAdd.Count == 1
                    && opsToAdd[0] is IfChainOp skinIf
                    && skinIf.Branches.Count == 1
                    && skinIf.Branches[0].ConditionRaw?.Contains("$pb_skin_active", StringComparison.OrdinalIgnoreCase) == true)
                {
                    opsToAdd = skinIf.Branches[0].Body;
                }

                foreach (var op in opsToAdd)
                {
                    var key = op switch
                    {
                        PbTextureSlotOp pb => $"{pb.PbSlotResource}={pb.TargetResourceRef ?? "null"}",
                        LegacyTextureSlotOp leg => $"ps-t{leg.PsSlotNumber}={leg.TargetResourceRef}",
                        RunOp r => $"run={r.TargetSection}",
                        IfChainOp ic => "if:" + LoweredDrawOpPrinter.PrintOps(new List<LoweredDrawOp> { ic }).Trim(),
                        _ => null
                    };
                    if (key is not null && !seenTopLines.Add(key)) continue;
                    combinedOps.Add(op);
                }
            }

            if (combinedOps.Count == 0 && epiloguePlan is null) continue;

            var boundPtOps = combinedOps.Count > 0
                ? BindOps(combinedOps, null, null, null, null, matCapSet, false)
                : [];
            var ptText = boundPtOps.Count > 0 ? LoweredDrawOpPrinter.PrintOps(boundPtOps) : string.Empty;
            if (string.IsNullOrWhiteSpace(ptText) && epiloguePlan is null) continue;

            var hasConditionalSkip = ContainsHandlingSkip(boundPtOps);
            var hasSetTextures = ptText.Contains(Dx12ModService.SharedSetTexturesCommandListName, StringComparison.OrdinalIgnoreCase);
            var callsPbHelper = DrawLoweringPass.EnumerateAllOps(boundPtOps)
                .OfType<RunOp>()
                .Any(r => plan.LoweredHelperCommandLists.TryGetValue(r.TargetSection, out var hOps)
                          && DrawLoweringPass.EnumerateAllOps(hOps).Any(o => o is PbTextureSlotOp));
            var hasPbSlot = hasSetTextures
                            || callsPbHelper
                            || ptText.Contains(@"Resource\PB\", StringComparison.OrdinalIgnoreCase);
            var isFacePart = part.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase);
            var dedicatedPtFilterIndex = part.PureTextureFilterIndex is int ptFi
                && skin.ShaderFilters?.Any(f => f.FilterIndex == ptFi) == true
                ? ptFi
                : (int?)null;

            void EmitPureTexBody(StringBuilder dst)
            {
                if (dedicatedPtFilterIndex is int dedicatedFi)
                {
                    dst.AppendLine($"if ps == {dedicatedFi}");
                    foreach (var line in ptText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        dst.AppendLine("    " + line);
                    }
                    dst.AppendLine("endif");
                }
                else if (options.UseSharedCoreFallbackResources && hasPbSlot)
                {
                    dst.AppendLine(ptText);
                    if (!hasSetTextures)
                    {
                        dst.AppendLine($"run = {Dx12ModService.SharedSetTexturesCommandListName}");
                    }
                }
                else if (isFacePart && skin.ShaderFilters is { Count: > 0 })
                {
                    dst.AppendLine("if ps == 3");
                    foreach (var line in ptText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        dst.AppendLine("    " + line);
                    }
                    if (hasFaceOutlineFilter)
                    {
                        dst.AppendLine("elif ps == 4");
                        foreach (var line in ptText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                        {
                            dst.AppendLine("    " + line.Replace("ps-t3", "ps-t2", StringComparison.OrdinalIgnoreCase));
                        }
                    }
                    dst.AppendLine("endif");
                }
                else if (skin.ShaderFilters is { Count: > 0 })
                {
                    dst.AppendLine("if ps != 2");
                    foreach (var line in ptText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        dst.AppendLine("    " + line);
                    }
                    dst.AppendLine("endif");
                }
                else
                {
                    dst.AppendLine(ptText);
                }
            }

            var availableRanges = part.Ranges
                .Where(r => r.IndexCount > 0 && !emittedDrawRangeKeys.Contains($"{drawHash.ToLowerInvariant()}:{r.FirstIndex}:{r.IndexCount}"))
                .ToList();
            var pureTexTagRes = EnsureTagOnlyPreSkinResource(part);

            if (availableRanges.Count > 0)
            {
                var callerDrawStubIdx = 0;
                foreach (var rng in availableRanges)
                {
                    if (IsSharedUnitQuadRange(part, rng))
                    {
                        bodySb.AppendLine($"; [V4 Guard] Skipped shared unit-quad IB {drawHash} (firstIndex=0, indexCount=6) for {part.PartId}/{rng.SubpartName} to prevent fullscreen post-process collision.");
                        bodySb.AppendLine();
                        continue;
                    }
                    emittedDrawRangeKeys.Add($"{drawHash.ToLowerInvariant()}:{rng.FirstIndex}:{rng.IndexCount}");
                    bodySb.AppendLine($"[TextureOverride_{part.PartId}_{rng.SubpartName}_{ptIdx}PureTex]");
                    EmitDrawMatchHeaders(bodySb, part, rng);
                    if (!string.IsNullOrEmpty(pureTexTagRes))
                    {
                        bodySb.AppendLine($"match_preskin_output = {pureTexTagRes}");
                    }
                    if (allowDup) bodySb.AppendLine("allow_duplicate_hash = true");

                    string? callerDrawCsName = null;
                    if (!hasConditionalSkip && (dedicatedPtFilterIndex is not null || epiloguePlan is not null))
                    {
                        callerDrawStubIdx++;
                        var safeSubStub = Regex.Replace(rng.SubpartName ?? $"R{rng.FirstIndex}", @"[^A-Za-z0-9_]", "_");
                        callerDrawCsName = $"CustomShader_V4_PureTexCallerDraw_{ptIdx}_{callerDrawStubIdx}_{safeSubStub}";
                    }

                    var execSb = new StringBuilder();
                    if (!hasConditionalSkip) execSb.AppendLine("handling = skip");
                    foreach (var flag in plan.LegacyMatch.ActiveFlagsToInject) execSb.AppendLine($"{flag} = 1");
                    if (flagAssignmentsByDrawHash.TryGetValue(drawHash, out var extraPtFlags))
                    {
                        inlinedFlagDrawHashes.Add(drawHash);
                        foreach (var fl in extraPtFlags) execSb.AppendLine(fl);
                    }
                    if (epiloguePlan is not null)
                    {
                        foreach (var preLine in epiloguePlan.PreDrawCommonLines)
                        {
                            execSb.AppendLine(preLine);
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(ptText))
                    {
                        EmitPureTexBody(execSb);
                    }
                    if (!hasConditionalSkip)
                    {
                        if (callerDrawCsName is not null)
                        {
                            execSb.AppendLine($"run = {callerDrawCsName}");
                            if (epiloguePlan is not null)
                            {
                                foreach (var postLine in epiloguePlan.PostDrawResetLines)
                                {
                                    execSb.AppendLine(postLine);
                                }
                            }
                        }
                        else
                        {
                            execSb.AppendLine($"drawindexed = {rng.IndexCount}, {rng.FirstIndex}, 0");
                        }
                    }

                    if (needsSkinActiveGuard)
                    {
                        bodySb.AppendLine("if $pb_skin_active == 1");
                        foreach (var el in execSb.ToString().Split(["\r\n", "\n"], StringSplitOptions.None))
                        {
                            if (!string.IsNullOrWhiteSpace(el)) bodySb.AppendLine("    " + el);
                        }
                        bodySb.AppendLine("endif");
                    }
                    else
                    {
                        bodySb.Append(execSb);
                    }
                    bodySb.AppendLine();

                    if (callerDrawCsName is not null)
                    {
                        bodySb.AppendLine($"[{callerDrawCsName}]");
                        bodySb.AppendLine("scope = caller");
                        if (epiloguePlan is not null)
                        {
                            bodySb.AppendLine($"ps_epilogue = {epiloguePlan.EpilogueRelativePath}");
                        }
                        bodySb.AppendLine($"drawindexed = {rng.IndexCount}, {rng.FirstIndex}, 0");
                        bodySb.AppendLine();
                    }
                }
            }
            else if (!part.Ranges.Any(r => r.IndexCount > 0))
            {
                bodySb.AppendLine($"[TextureOverride_{part.PartId}_{ptIdx}]");
                EmitDrawMatchHeaders(bodySb, part);
                if (!string.IsNullOrEmpty(pureTexTagRes))
                {
                    bodySb.AppendLine($"match_preskin_output = {pureTexTagRes}");
                }
                if (allowDup) bodySb.AppendLine("allow_duplicate_hash = true");

                var execSb = new StringBuilder();
                if (flagAssignmentsByDrawHash.TryGetValue(drawHash, out var extraPtFlags))
                {
                    inlinedFlagDrawHashes.Add(drawHash);
                    foreach (var fl in extraPtFlags) execSb.AppendLine(fl);
                }
                EmitPureTexBody(execSb);

                if (needsSkinActiveGuard)
                {
                    bodySb.AppendLine("if $pb_skin_active == 1");
                    foreach (var el in execSb.ToString().Split(["\r\n", "\n"], StringSplitOptions.None))
                    {
                        if (!string.IsNullOrWhiteSpace(el)) bodySb.AppendLine("    " + el);
                    }
                    bodySb.AppendLine("endif");
                }
                else
                {
                    bodySb.Append(execSb);
                }
                bodySb.AppendLine();
            }
        }

        // 13. Standalone `FlagOnly` triggers.
        foreach (var flagGroup in plan.PureTexPlans
                     .Where(p => p.Override.IsFlagOnly)
                     .GroupBy(p => GetDrawMatchHash(p.TargetPart), StringComparer.OrdinalIgnoreCase))
        {
            var firstItem = flagGroup.First();
            var drawHash = GetDrawMatchHash(firstItem.TargetPart);
            if (inlinedFlagDrawHashes.Contains(drawHash)) continue;
            if (!flagAssignmentsByDrawHash.TryGetValue(drawHash, out var uniqueFlags) || uniqueFlags.Count == 0) continue;

            var flagRanges = firstItem.TargetPart.Ranges.Where(r => r.IndexCount > 0).ToList();
            if (flagRanges.Count > 0)
            {
                for (var rIdx = 0; rIdx < flagRanges.Count; rIdx++)
                {
                    ptIdx++;
                    var rng = flagRanges[rIdx];
                    var rangeSuffix = flagRanges.Count == 1 ? string.Empty : $"_r{rIdx}";
                    bodySb.AppendLine($"[TextureOverride_{firstItem.TargetPart.PartId}_Flag_{ptIdx}{rangeSuffix}]");
                    EmitDrawMatchHeaders(bodySb, firstItem.TargetPart, rng);
                    foreach (var fl in uniqueFlags) bodySb.AppendLine(fl);
                    bodySb.AppendLine();
                }
            }
            else
            {
                ptIdx++;
                bodySb.AppendLine($"[TextureOverride_{firstItem.TargetPart.PartId}_Flag_{ptIdx}]");
                EmitDrawMatchHeaders(bodySb, firstItem.TargetPart);
                foreach (var fl in uniqueFlags) bodySb.AppendLine(fl);
                bodySb.AppendLine();
            }
        }

        // 14. Reachable helper CommandLists (with materialized cmd-local vb1/ib buffers).
        foreach (var helperSec in plan.ReachableHelperSections)
        {
            if (assets.HelperAuxVb1ByCmd.TryGetValue(helperSec.Name, out var hVb1s))
            {
                foreach (var (outName, stride, rel) in hVb1s)
                {
                    bodySb.AppendLine($"[{outName}]");
                    bodySb.AppendLine("type = Buffer");
                    bodySb.AppendLine($"stride = {stride}");
                    bodySb.AppendLine($"filename = {rel}");
                    bodySb.AppendLine();
                }
            }
            if (assets.HelperAuxIbByCmd.TryGetValue(helperSec.Name, out var hIbs))
            {
                foreach (var (outName, fmt, rel) in hIbs)
                {
                    bodySb.AppendLine($"[{outName}]");
                    bodySb.AppendLine("type = Buffer");
                    bodySb.AppendLine($"format = {fmt}");
                    bodySb.AppendLine($"filename = {rel}");
                    bodySb.AppendLine();
                }
            }

            bodySb.AppendLine($"[{helperSec.Name}]");
            if (plan.LoweredHelperCommandLists.TryGetValue(helperSec.Name, out var loweredOps))
            {
                assets.HelperIbRenameByCmd.TryGetValue(helperSec.Name, out var hIbMap);
                assets.HelperVb1RenameByCmd.TryGetValue(helperSec.Name, out var hVb1Map);
                var boundHelper = BindOps(
                    loweredOps,
                    hIbMap,
                    hVb1Map,
                    null,
                    null,
                    matCapSet,
                    false,
                    plan.NeedsCurrentIbTracker,
                    plan.NeedsCurrentVb1Tracker,
                    runTargetRenameMap: activeRunRenameMap);
                if (albedoOpticsMap.Count > 0)
                {
                    boundHelper = RewriteOpsForAlbedoOptics(boundHelper, albedoOpticsMap, diffuseWritingHelpers, emittedAlbedoOpticsShaders);
                }
                if (inlinePsSectionsByName.Count > 0)
                {
                    boundHelper = RewriteOpsForInlinePsRabbitFx(boundHelper, inlinePsSectionsByName, emittedInlineCutoutShaders);
                }
                var printed = LoweredDrawOpPrinter.PrintOps(boundHelper);
                if (!string.IsNullOrWhiteSpace(printed))
                {
                    bodySb.AppendLine(printed);
                }
            }
            else
            {
                bodySb.AppendLine(FormatSectionBodyTrimmed(helperSec));
            }
            bodySb.AppendLine();
        }

        // 15. 2D UI Overlay CustomShaders.
        foreach (var uiSec in plan.UiOverlayShaderSections)
        {
            var (vsRel, psRel) = assets.UiShaderRelPaths.TryGetValue(uiSec.Name, out var shaderPair)
                ? shaderPair
                : ("shaders\\generic_draw_2d_dx12.hlsl", "shaders\\generic_draw_2d_dx12.hlsl");
            var uiBodyRaw = IniParser.FormatSectionBody(uiSec);
            bodySb.AppendLine($"[{uiSec.Name}]");
            if (vsRel.StartsWith("cs:", StringComparison.Ordinal))
            {
                bodySb.AppendLine($"cs = {vsRel[3..]}");
            }
            else
            {
                bodySb.AppendLine($"vs = {vsRel}");
                if (Regex.IsMatch(uiBodyRaw, @"^[ \t]*gs[ \t]*=[ \t]*(?!null\b)\S+", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    bodySb.AppendLine($"gs = {vsRel}");
                }
                bodySb.AppendLine($"ps = {psRel}");
            }
            foreach (var rawLine in uiBodyRaw.Split(['\r', '\n']))
            {
                var t = rawLine.Trim();
                if (string.IsNullOrEmpty(t) || t.StartsWith(';')) continue;
                if (Regex.IsMatch(t, @"^(?:vs|ps|cs|hs|ds|gs)\s*=", RegexOptions.IgnoreCase)) continue;
                if (Regex.IsMatch(t, @"^run\s*=\s*BuiltInCommandList", RegexOptions.IgnoreCase)) continue;
                t = Regex.Replace(t, @"^(o0\s*=\s*set_viewport)\s+no_view_cache\s+(bb\b)", "$1 $2", RegexOptions.IgnoreCase);
                bodySb.AppendLine(t);
            }
            bodySb.AppendLine();
        }

        // 16. 2D RWTexture2D Compute CustomShaders.
        foreach (var texCs in plan.TextureComputeShaders)
        {
            if (!assets.TexComputeShaderFiles.TryGetValue(texCs.Name, out var outCsFile)) continue;
            bodySb.AppendLine($"[{texCs.Name}]");
            bodySb.AppendLine($@"cs = shaders\{outCsFile}");
            var hasExplicitT120 = Regex.IsMatch(texCs.Body, @"^[ \t]*cs-t120[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            var needsIniParamsT120 = !hasExplicitT120
                && Regex.IsMatch(texCs.Body, @"^[ \t]*[xyzw]\d+[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            var emittedT120 = false;
            foreach (var rawLine in texCs.Body.Split(['\r', '\n']))
            {
                var t = rawLine.Trim();
                if (string.IsNullOrEmpty(t) || t.StartsWith(';')) continue;
                if (Regex.IsMatch(t, @"^cs\s*=", RegexOptions.IgnoreCase)) continue;
                if (needsIniParamsT120 && !emittedT120 && Regex.IsMatch(t, @"^dispatch\s*=", RegexOptions.IgnoreCase))
                {
                    bodySb.AppendLine("cs-t120 = IniParams");
                    emittedT120 = true;
                }
                bodySb.AppendLine(t);
            }
            if (needsIniParamsT120 && !emittedT120)
            {
                bodySb.AppendLine("cs-t120 = IniParams");
            }
            bodySb.AppendLine();
        }

        // 17. Referenced non-HLSL Blend CustomShaders (sanitizing bare caller-PSO SRC_ALPHA).
        var inlinePsSectionNames = plan.Graph.EmittedInlinePsShaderSections
            .Select(s => s.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var csName in plan.ReferencedBlendCustomShaders.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (inlinePsSectionNames.Contains(csName)) continue;
            if (!plan.BlendCustomShaderSections.TryGetValue(csName, out var csSec)) continue;
            bodySb.AppendLine($"[{csSec.Name}]");
            if (rfxBlendWrappers.TryGetValue(csSec.Name, out var wrapper))
            {
                bodySb.AppendLine(wrapper.SanitizedBody);
                bodySb.AppendLine();
                bodySb.AppendLine($"[{wrapper.CutoutCsName}]");
                bodySb.AppendLine(wrapper.CutoutBody);
                bodySb.AppendLine();
                bodySb.AppendLine($"[{wrapper.WrapperCmdListName}]");
                if (wrapper.IsAuto)
                {
                    bodySb.AppendLine(@"$\\PB\\rfx_auto = 1".Replace(@"\\", @"\"));
                }
                else
                {
                    bodySb.AppendLine(@"$\\PB\\rfx_auto = 0".Replace(@"\\", @"\"));
                    bodySb.AppendLine($@"$\PB\rfx_count = {wrapper.CountExpr}");
                    bodySb.AppendLine($@"$\PB\rfx_start = {wrapper.StartExpr}");
                    bodySb.AppendLine($@"$\PB\rfx_base = {wrapper.BaseExpr}");
                }
                bodySb.AppendLine(@"run = CommandList\PB\RFXCutoutPrepass");
                bodySb.AppendLine(@"if $\PB\rfx_cutout_ready == 1");
                bodySb.AppendLine($"    run = {wrapper.CutoutCsName}");
                bodySb.AppendLine(@"elif $\PB\rfx_cutout_ready == 0");
                bodySb.AppendLine($"    run = {csSec.Name}");
                bodySb.AppendLine("endif");
                bodySb.AppendLine();
                continue;
            }
            string csBody;
            if (plan.LoweredHelperCommandLists.TryGetValue(csSec.Name, out var loweredCs))
            {
                var boundCs = BindOps(loweredCs, null, null, null, null, matCapSet, false);
                csBody = LoweredDrawOpPrinter.PrintOps(boundCs);
            }
            else
            {
                csBody = FormatSectionBodyTrimmed(csSec);
            }
            bodySb.AppendLine(V3ScheduleEmitter.SanitizeCallerBlendCustomShader(csBody));
            bodySb.AppendLine();
        }

        // 17b. Real-time view-dependent Albedo optical basis caller CustomShaders (Phase 3).
        foreach (var entry in emittedAlbedoOpticsShaders.Values.OrderBy(e => e.CsName, StringComparer.Ordinal))
        {
            bodySb.AppendLine($"[{entry.CsName}]");
            bodySb.AppendLine("scope = caller");
            if (entry.Cutout)
            {
                bodySb.AppendLine("depth_func = equal");
                bodySb.AppendLine("depth_write_mask = zero");
            }
            bodySb.AppendLine($"ps_epilogue = {entry.Binding.EpilogueRelativePath}");
            bodySb.AppendLine($"ps_aux0 = {entry.Binding.GrazeResourceName}");
            bodySb.AppendLine($"ps_aux1 = {entry.Binding.FaceResourceName}");
            bodySb.AppendLine(entry.DrawLine);
            bodySb.AppendLine();
        }

        // 17c. Real-time multi-stage inline DXIL PS epilogue caller CustomShaders (PB_DXIL_INLINE_V2).
        foreach (var inlineSec in plan.Graph.EmittedInlinePsShaderSections)
        {
            bodySb.AppendLine($"[{inlineSec.Name}]");
            bodySb.AppendLine(FormatSectionBodyTrimmed(inlineSec));
            bodySb.AppendLine();
        }
        foreach (var cutoutSec in emittedInlineCutoutShaders.Values.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            bodySb.AppendLine($"[{cutoutSec.Name}]");
            bodySb.AppendLine(FormatSectionBodyTrimmed(cutoutSec));
            bodySb.AppendLine();
        }

        // 18. `[Resource_OriginalT7]` / IA tracker aliases & all live `[Resource*]` sections (with 256B CBV UAV alignment!).
        if (plan.NeedsOriginalT7)
        {
            bodySb.AppendLine("[Resource_OriginalT7]");
            bodySb.AppendLine();
        }
        if (plan.NeedsCurrentIbTracker)
        {
            bodySb.AppendLine("[Resource_V4_CurIb]");
            bodySb.AppendLine();
        }
        if (plan.NeedsCurrentVb1Tracker)
        {
            bodySb.AppendLine("[Resource_V4_CurVb1]");
            bodySb.AppendLine();
        }

        foreach (var r in assets.LiveResources)
        {
            bodySb.AppendLine($"[{r.ResourceName}]");
            if (r.RawPayloadBody is not null)
            {
                bodySb.AppendLine(r.RawPayloadBody.TrimEnd());
                bodySb.AppendLine();
                continue;
            }

            var needsCbvAlign = plan.CbPatchAlignedUavResources.Contains(r.ResourceName);
            var elemBytes = needsCbvAlign ? TryResolveBufferElementByteSize(r.Properties) : 0;
            var hasComputeScope = false;
            var hasComputeFullWrite = false;

            if (r.IsRwTexture2D && r.RwTexType is not null)
            {
                bodySb.AppendLine($"type = {r.RwTexType}");
            }

            foreach (var (k, v) in r.Properties)
            {
                if (k.Equals("filename", StringComparison.OrdinalIgnoreCase)) continue;
                if (r.IsRwTexture2D && k.Equals("type", StringComparison.OrdinalIgnoreCase)) continue;
                if (k.Equals("compute_scope", StringComparison.OrdinalIgnoreCase)) hasComputeScope = true;
                if (k.Equals("compute_full_write", StringComparison.OrdinalIgnoreCase)) hasComputeFullWrite = true;

                if (needsCbvAlign
                    && k.Equals("array", StringComparison.OrdinalIgnoreCase)
                    && elemBytes > 0
                    && (256 % elemBytes) == 0
                    && int.TryParse(v, out var count)
                    && count > 0)
                {
                    var alignElems = 256 / elemBytes;
                    var aligned = ((count + alignElems - 1) / alignElems) * alignElems;
                    bodySb.AppendLine($"array = {aligned}");
                    continue;
                }

                bodySb.AppendLine($"{k} = {v}");
            }

            if (r.RelFilePath is not null)
            {
                bodySb.AppendLine($"filename = {r.RelFilePath}");
            }

            if (needsCbvAlign)
            {
                if (!hasComputeScope) bodySb.AppendLine("compute_scope = command_list");
                if (!hasComputeFullWrite) bodySb.AppendLine("compute_full_write = 1");
            }
            bodySb.AppendLine();
        }

        if (assets.EmitFlatNormalMap)
        {
            bodySb.AppendLine("[Resource_PB_FlatNormalMap]");
            bodySb.AppendLine(@"filename = PortTextures\FlatNormalMap.dds");
            bodySb.AppendLine();
        }
        if (assets.EmitEmptyGlowMap)
        {
            bodySb.AppendLine("[Resource_PB_EmptyGlowMap]");
            bodySb.AppendLine(@"filename = PortTextures\EmptyGlowMap.dds");
            bodySb.AppendLine();
        }

        // 19. Assemble header + `[Constants]` + canonical identifier casing.
        var bodyText = bodySb.ToString();
        var declaredGlobals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var constLines = new List<string>();
        foreach (var stmt in plan.MergedConstantsStmts)
        {
            var tmpSec = new IniSectionNode("Constants", IniSectionKind.Constants, 0, 0, [stmt]);
            var formatted = IniParser.FormatSectionBody(tmpSec).TrimEnd();
            if (stmt is IniVarDeclStmt vd && vd.IsGlobal)
            {
                if (declaredGlobals.Add(vd.VariableName) && !string.IsNullOrWhiteSpace(formatted))
                {
                    constLines.Add(formatted);
                }
            }
            else if (!string.IsNullOrWhiteSpace(formatted))
            {
                constLines.Add(formatted);
            }
        }

        // Safety net: ensure any `$var` referenced in emitted sections is declared in `[Constants]` for strict validation.
        foreach (var (sName, sBody) in Dx11IniSyntax.ParseSections(bodyText))
        {
            if (sName.Equals("Constants", StringComparison.OrdinalIgnoreCase)
                || sName.StartsWith("ShaderRegex", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var locals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var strippedSb = new StringBuilder(sBody.Length);
            foreach (var rawLine in sBody.Split(['\r', '\n']))
            {
                var semi = rawLine.IndexOf(';');
                strippedSb.AppendLine(semi >= 0 ? rawLine[..semi] : rawLine);
            }
            var stripped = strippedSb.ToString();
            foreach (Match lm in Regex.Matches(stripped, @"^[ \t]*local\s+(\$[A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                locals.Add(lm.Groups[1].Value);
            }
            foreach (Match vm in VarTokenRegex.Matches(stripped))
            {
                var v = vm.Value;
                if (!locals.Contains(v) && declaredGlobals.Add(v))
                {
                    constLines.Add($"global {v} = 0");
                }
            }
        }

        var fullSb = new StringBuilder();
        fullSb.AppendLine("; Auto-converted to Project Bunny DX12 Native 2.0 (Converter V4 Graph Compiler)");
        fullSb.AppendLine($"; Mod: {assets.ModDisplayName} | Character: {profile.DisplayName} | Skin: {skin.DisplayName} (v{skin.GameVersion})");
        fullSb.AppendLine();

        if (constLines.Count > 0)
        {
            fullSb.AppendLine("[Constants]");
            foreach (var cl in constLines)
            {
                fullSb.AppendLine(cl);
            }
            fullSb.AppendLine();
        }

        fullSb.Append(bodyText);

        var finalIni = V3ScheduleEmitter.NormalizeIdentifierCasing(fullSb.ToString().TrimEnd() + Environment.NewLine);
        return finalIni;
    }

    private static void EmitMaterializedDrawResources(MaterializedDrawAssets drawAssets, StringBuilder sb)
    {
        if (drawAssets.So0Merge is { } so0)
        {
            sb.AppendLine($"[{so0.MergedTexcoordResName}]");
            sb.AppendLine("type = Buffer");
            sb.AppendLine($"stride = {so0.TexcoordStride}");
            sb.AppendLine($"filename = PortMeshes\\{so0.MergedTexcoordFileName}");
            sb.AppendLine();

            sb.AppendLine($"[{so0.MergedBlendResName}]");
            sb.AppendLine("type = Buffer");
            sb.AppendLine($"stride = {so0.BlendStride}");
            sb.AppendLine($"filename = PortMeshes\\{so0.MergedBlendFileName}");
            sb.AppendLine();

            sb.AppendLine($"[{so0.MergedIndexResName}]");
            sb.AppendLine("type = Buffer");
            sb.AppendLine($"format = {so0.MergedIndexFormat}");
            sb.AppendLine($"filename = PortMeshes\\{so0.MergedIndexFileName}");
            sb.AppendLine();

            foreach (var step in so0.Steps)
            {
                if (step.GatherResName is not null && step.GatherFileName is not null)
                {
                    sb.AppendLine($"[{step.GatherResName}]");
                    sb.AppendLine("type = StructuredBuffer");
                    sb.AppendLine("stride = 4");
                    sb.AppendLine($"filename = PortMeshes\\{step.GatherFileName}");
                    sb.AppendLine();
                }

                sb.AppendLine($"[{step.OutResName}]");
                sb.AppendLine("type = RWStructuredBuffer");
                sb.AppendLine("stride = 40");
                sb.AppendLine($"array = {step.OutVertexCount}");
                sb.AppendLine("compute_scope = command_list");
                sb.AppendLine("compute_full_write = 1");
                sb.AppendLine();

                sb.AppendLine($"[{step.ShaderName}]");
                sb.AppendLine($"cs = shaders\\{step.ShaderFile}");
                sb.AppendLine($"cs-t0 = {step.SrcResName}");
                sb.AppendLine($"cs-t1 = {step.ProdResName}");
                if (step.GatherResName is not null)
                {
                    sb.AppendLine($"cs-t2 = {step.GatherResName}");
                }
                sb.AppendLine($"cs-u0 = {step.OutResName}");
                sb.AppendLine($"dispatch = {step.GroupsX}, 1, 1");
                sb.AppendLine();
            }
        }

        if (drawAssets.MergedMultiIb is { } multiIb)
        {
            sb.AppendLine($"[{multiIb.OutputResName}]");
            sb.AppendLine("type = Buffer");
            sb.AppendLine($"format = {multiIb.DxgiFormat}");
            sb.AppendLine($"filename = {multiIb.RelPath}");
            sb.AppendLine();
        }
        else
        {
            foreach (var ib in drawAssets.IndividualIbs)
            {
                sb.AppendLine($"[{ib.OutputResName}]");
                sb.AppendLine("type = Buffer");
                sb.AppendLine($"format = {ib.DxgiFormat}");
                sb.AppendLine($"filename = {ib.RelPath}");
                sb.AppendLine();
            }
        }

        foreach (var b in drawAssets.BorrowedDraws)
        {
            foreach (var ib in b.IbEntries)
            {
                sb.AppendLine($"[{ib.OutputResName}]");
                sb.AppendLine("type = Buffer");
                sb.AppendLine($"format = {ib.DxgiFormat}");
                sb.AppendLine($"filename = {ib.RelPath}");
                sb.AppendLine();
            }
        }

        foreach (var (auxName, stride, rel) in drawAssets.AuxVb1Entries)
        {
            sb.AppendLine($"[{auxName}]");
            sb.AppendLine("type = Buffer");
            sb.AppendLine($"stride = {stride}");
            sb.AppendLine($"filename = {rel}");
            sb.AppendLine();
        }
    }

    private static string InjectVb1TrackerIntoTexcoordBlock(string texcoordBlock)
    {
        var lines = texcoordBlock.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder(texcoordBlock.Length + 96);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (i > 0) sb.AppendLine();
            sb.Append(line);
            var m = Regex.Match(line, @"^([ \t]*)vb1[ \t]*=[ \t]*(?:ref[ \t]+)?(Resource[^\s;]+)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                sb.AppendLine();
                sb.Append($"{m.Groups[1].Value}Resource_V4_CurVb1 = ref {m.Groups[2].Value}");
            }
        }
        return sb.ToString();
    }

    private sealed record RfxBlendWrapperPlan(
        string WrapperCmdListName,
        string CutoutCsName,
        string SanitizedBody,
        string CutoutBody,
        bool IsAuto,
        string CountExpr,
        string StartExpr,
        string BaseExpr);

    private static bool TryBuildRfxBlendWrapper(
        string csName,
        string sanitizedBody,
        out RfxBlendWrapperPlan wrapper)
    {
        wrapper = null!;
        if (string.IsNullOrWhiteSpace(sanitizedBody)
            || !sanitizedBody.Contains("BLEND_FACTOR", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(sanitizedBody, @"^\s*ps\s*=", RegexOptions.IgnoreCase | RegexOptions.Multiline))
        {
            return false;
        }

        var lines = sanitizedBody.Replace("\r\n", "\n").Split('\n');
        var depth = 0;
        var drawLineIdx = -1;
        var drawArgs = string.Empty;
        for (var i = 0; i < lines.Length; i++)
        {
            var code = lines[i].Split(';')[0].Trim();
            if (code.StartsWith("if ", StringComparison.OrdinalIgnoreCase)
                || code.Equals("if", StringComparison.OrdinalIgnoreCase))
            {
                depth++;
                continue;
            }
            if (code.StartsWith("endif", StringComparison.OrdinalIgnoreCase))
            {
                if (depth > 0) depth--;
                continue;
            }
            var m = Regex.Match(code, @"^drawindexed\s*=\s*(.+)$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                if (depth > 0 || drawLineIdx >= 0)
                {
                    return false;
                }
                drawLineIdx = i;
                drawArgs = m.Groups[1].Value.Trim();
            }
        }

        if (drawLineIdx < 0 || string.IsNullOrWhiteSpace(drawArgs))
        {
            return false;
        }

        bool isAuto;
        string countExpr = "0", startExpr = "0", baseExpr = "0";
        if (drawArgs.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            isAuto = true;
        }
        else
        {
            isAuto = false;
            var parts = drawArgs.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length is < 2 or > 3 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
            {
                return false;
            }
            countExpr = parts[0];
            startExpr = parts[1];
            baseExpr = parts.Length == 3 && !string.IsNullOrWhiteSpace(parts[2]) ? parts[2] : "0";
        }

        var cutoutLines = new List<string>(lines.Length + 2);
        for (var i = 0; i < lines.Length; i++)
        {
            var code = lines[i].Split(';')[0].Trim();
            if (Regex.IsMatch(code, @"^(?:depth_func|depth_write_mask)\s*=", RegexOptions.IgnoreCase))
            {
                continue;
            }
            if (i == drawLineIdx)
            {
                cutoutLines.Add("depth_func = equal");
                cutoutLines.Add("depth_write_mask = zero");
            }
            cutoutLines.Add(lines[i]);
        }

        wrapper = new RfxBlendWrapperPlan(
            WrapperCmdListName: $"CommandList_V4_RfxBlend_{csName}",
            CutoutCsName: $"{csName}_RfxCutout",
            SanitizedBody: sanitizedBody,
            CutoutBody: string.Join(Environment.NewLine, cutoutLines),
            IsAuto: isAuto,
            CountExpr: countExpr,
            StartExpr: startExpr,
            BaseExpr: baseExpr);
        return true;
    }

    private static IReadOnlyList<LoweredDrawOp> BindOps(
        IReadOnlyList<LoweredDrawOp> ops,
        IReadOnlyDictionary<string, string>? ibRenameMap,
        IReadOnlyDictionary<string, string>? vbRenameMap,
        IReadOnlyDictionary<(int Count, int Start, int Base), (int Count, int Start, int Base)>? singleIbDrawRemap,
        IReadOnlyList<LoweredDrawOp>? conditionalPrependedOps,
        IReadOnlySet<string> matCapResources,
        bool isConditionalGeom,
        bool trackCurrentIb = false,
        bool trackCurrentVb1 = false,
        IReadOnlyDictionary<int, MaterializedBorrowedAssets>? borrowedByIndex = null,
        IReadOnlyDictionary<string, string>? runTargetRenameMap = null)
    {
        var result = new List<LoweredDrawOp>(ops.Count);
        foreach (var op in ops)
        {
            switch (op)
            {
                case PbTextureSlotOp pb when pb.PbSlotResource.Equals(Dx12ModService.SharedGlowMapResourceName, StringComparison.OrdinalIgnoreCase)
                                             && pb.TargetResourceRef is not null
                                             && matCapResources.Contains(pb.TargetResourceRef):
                    // Preserve direct `ps-t7 = ref <MatCapArray>` binding (Intent B Texture2DArray MatCap override).
                    result.Add(new AssignOp(LoweredDrawPhase.Normal, "ps-t7", $"ref {pb.TargetResourceRef}"));
                    break;

                case PbTextureSlotOp pb when pb.TargetResourceRef is not null:
                    result.Add(pb with { TargetResourceRef = NormalizeZzmiRhs(pb.TargetResourceRef) });
                    break;

                case LegacyTextureSlotOp leg:
                    var normLegRef = NormalizeZzmiRhs(leg.TargetResourceRef);
                    if (matCapResources.Contains(normLegRef)
                        && !normLegRef.StartsWith("ref ", StringComparison.OrdinalIgnoreCase))
                    {
                        normLegRef = "ref " + normLegRef;
                    }
                    result.Add(leg with { TargetResourceRef = normLegRef });
                    break;

                case ResourceBindOp bind:
                    var mapped = bind.ResourceRef;
                    if (bind.TargetSlot.Equals("ib", StringComparison.OrdinalIgnoreCase)
                        && ibRenameMap is not null
                        && ibRenameMap.TryGetValue(mapped, out var newIb))
                    {
                        mapped = newIb;
                    }
                    else if (vbRenameMap is not null && vbRenameMap.TryGetValue(mapped, out var newVb))
                    {
                        mapped = newVb;
                    }
                    var isCondIbBind = bind.TargetSlot.Equals("ib", StringComparison.OrdinalIgnoreCase)
                        && isConditionalGeom
                        && conditionalPrependedOps is not null;
                    if (isCondIbBind
                        && result.Count > 0
                        && result[^1] is ResourceBindOp { TargetSlot: var prevSlot, ResourceRef: var prevVb1 }
                        && prevSlot.Equals("vb1", StringComparison.OrdinalIgnoreCase)
                        && conditionalPrependedOps!.Any(p =>
                            p is RawPassthroughOp raw
                            && raw.Text.Trim().Equals($"vb1 = {prevVb1}", StringComparison.OrdinalIgnoreCase)))
                    {
                        result.RemoveAt(result.Count - 1);
                    }
                    var prep = isCondIbBind
                        ? conditionalPrependedOps
                        : (bind.PrependedOps is not null
                            ? BindOps(bind.PrependedOps, ibRenameMap, vbRenameMap, singleIbDrawRemap, conditionalPrependedOps, matCapResources, isConditionalGeom, trackCurrentIb, trackCurrentVb1, borrowedByIndex, runTargetRenameMap)
                            : null);
                    result.Add(bind with { ResourceRef = mapped, PrependedOps = prep });
                    if (bind.TrackAsCurrent
                        && !mapped.Equals("null", StringComparison.OrdinalIgnoreCase))
                    {
                        var refExpr = mapped.StartsWith("ref ", StringComparison.OrdinalIgnoreCase) ? mapped : $"ref {mapped}";
                        if (trackCurrentIb
                            && bind.TargetSlot.Equals("ib", StringComparison.OrdinalIgnoreCase)
                            && !mapped.Contains("Resource_V4_CurIb", StringComparison.OrdinalIgnoreCase))
                        {
                            result.Add(new AssignOp(LoweredDrawPhase.Normal, "Resource_V4_CurIb", refExpr));
                        }
                        else if (trackCurrentVb1
                                 && bind.TargetSlot.Equals("vb1", StringComparison.OrdinalIgnoreCase)
                                 && !mapped.Contains("Resource_V4_CurVb1", StringComparison.OrdinalIgnoreCase))
                        {
                            result.Add(new AssignOp(LoweredDrawPhase.Normal, "Resource_V4_CurVb1", refExpr));
                        }
                    }
                    break;

                case DrawIndexedOp { Count: { } c } di when singleIbDrawRemap is not null
                                                            && singleIbDrawRemap.TryGetValue((c, di.Start, di.BaseVertex), out var remapped):
                    result.Add(new DrawIndexedOp(remapped.Count, remapped.Start, remapped.Base));
                    break;

                case TtlDrawOp { Count: { } tc } td when singleIbDrawRemap is not null
                                                         && singleIbDrawRemap.TryGetValue((tc, td.Start ?? 0, td.BaseVertex ?? 0), out var remappedTtl):
                    result.Add(td with { Count = remappedTtl.Count, Start = remappedTtl.Start, BaseVertex = remappedTtl.Base });
                    break;

                case RfxDrawOp { Count: { } rc } rd when singleIbDrawRemap is not null
                                                         && singleIbDrawRemap.TryGetValue((rc, rd.Start, rd.BaseVertex), out var remappedRfx):
                    result.Add(new RfxDrawOp(remappedRfx.Count, remappedRfx.Start, remappedRfx.Base));
                    break;

                case KmcDrawOp { Count: { } kc } kd when singleIbDrawRemap is not null
                                                         && singleIbDrawRemap.TryGetValue((kc, kd.Start, kd.BaseVertex), out var remappedKmc):
                    result.Add(new KmcDrawOp(remappedKmc.Count, remappedKmc.Start, remappedKmc.Base));
                    break;

                case VarDeclOp vd when vd.InitialValueExpr is not null:
                    result.Add(vd with { InitialValueExpr = NormalizeZzmiRhs(vd.InitialValueExpr) });
                    break;

                case RawPassthroughOp raw:
                    result.Add(raw with { Text = NormalizeZzmiRhs(raw.Text) });
                    break;

                case AssignOp a:
                    result.Add(a with { ValueExpr = NormalizeZzmiRhs(a.ValueExpr) });
                    break;

                case RunOp ro when runTargetRenameMap is not null
                                   && runTargetRenameMap.TryGetValue(ro.TargetSection, out var mappedTarget):
                    result.Add(ro with { TargetSection = mappedTarget });
                    break;

                case IfChainOp ic:
                    var branches = ic.Branches
                        .Select(b => b with
                        {
                            ConditionRaw = b.ConditionRaw is not null ? NormalizeZzmiRhs(b.ConditionRaw) : null,
                            Body = BindOps(b.Body, ibRenameMap, vbRenameMap, singleIbDrawRemap, conditionalPrependedOps, matCapResources, isConditionalGeom, trackCurrentIb, trackCurrentVb1, borrowedByIndex, runTargetRenameMap)
                        })
                        .ToList();
                    result.Add(new IfChainOp(branches));
                    break;

                case BorrowedSo0ScopeOp bs:
                    if (borrowedByIndex is not null && borrowedByIndex.TryGetValue(bs.BorrowIndex, out var bAsset))
                    {
                        result.Add(new ResourceBindOp("vb0", bAsset.ProducerSkinnedOutRes));
                        if (!string.IsNullOrEmpty(bAsset.ProducerTexcoordBlock))
                        {
                            var bTexBlock = trackCurrentVb1
                                ? InjectVb1TrackerIntoTexcoordBlock(bAsset.ProducerTexcoordBlock)
                                : bAsset.ProducerTexcoordBlock;
                            foreach (var line in bTexBlock.Replace("\r\n", "\n").Split('\n'))
                            {
                                if (!string.IsNullOrWhiteSpace(line))
                                {
                                    result.Add(new RawPassthroughOp(line));
                                }
                            }
                        }
                        if (!string.IsNullOrEmpty(bAsset.ProducerBlendBlock))
                        {
                            foreach (var line in bAsset.ProducerBlendBlock.Replace("\r\n", "\n").Split('\n'))
                            {
                                if (!string.IsNullOrWhiteSpace(line))
                                {
                                    result.Add(new RawPassthroughOp(line));
                                }
                            }
                        }
                        result.Add(new ResourceBindOp("vb3", bAsset.ProducerSkinnedOutRes));
                        if (bAsset.IbEntries.Count == 1 && !HasIbAssignInOps(bs.Body))
                        {
                            var bIbName = bAsset.IbEntries[0].OutputResName;
                            result.Add(new ResourceBindOp("ib", bIbName));
                            if (trackCurrentIb)
                            {
                                result.Add(new AssignOp(LoweredDrawPhase.Normal, "Resource_V4_CurIb", $"ref {bIbName}"));
                            }
                        }
                        var boundBorrow = BindOps(
                            bs.Body,
                            bAsset.IbRenameMap,
                            vbRenameMap,
                            bAsset.DrawRemap,
                            conditionalPrependedOps: null,
                            matCapResources,
                            isConditionalGeom: false,
                            trackCurrentIb,
                            trackCurrentVb1,
                            borrowedByIndex: null);
                        if (bAsset.DrawRemap is not null)
                        {
                            boundBorrow = PresentAndControlFlowPass.OptimizeDrawOps(boundBorrow);
                        }
                        result.AddRange(boundBorrow);
                    }
                    else
                    {
                        result.AddRange(BindOps(bs.Body, ibRenameMap, vbRenameMap, singleIbDrawRemap, conditionalPrependedOps: null, matCapResources, isConditionalGeom: false, trackCurrentIb, trackCurrentVb1, borrowedByIndex: null));
                    }
                    break;

                default:
                    result.Add(op);
                    break;
            }
        }
        return result;
    }

    private static string NormalizeZzmiRhs(string text) =>
        text.Contains(@"Resource\ZZMI\", StringComparison.OrdinalIgnoreCase)
            ? ZzmiRhsSlotRegex.Replace(text, @"Resource\PB\$1")
            : text;

    private static bool HasIbAssignInPrimaryOps(IReadOnlyList<LoweredDrawOp> ops)
    {
        foreach (var op in ops)
        {
            if (op is BorrowedSo0ScopeOp) continue;
            if ((op is ResourceBindOp b && b.TargetSlot.Equals("ib", StringComparison.OrdinalIgnoreCase))
                || (op is AssignOp a && a.Target.Equals("ib", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            if (op is IfChainOp ic && ic.Branches.Any(br => HasIbAssignInPrimaryOps(br.Body)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasIbAssignInOps(IReadOnlyList<LoweredDrawOp> ops) =>
        DrawLoweringPass.EnumerateAllOps(ops).Any(o =>
            (o is ResourceBindOp b && b.TargetSlot.Equals("ib", StringComparison.OrdinalIgnoreCase))
            || (o is AssignOp a && a.Target.Equals("ib", StringComparison.OrdinalIgnoreCase)));

    private static bool ContainsHandlingSkip(IReadOnlyList<LoweredDrawOp> ops) =>
        DrawLoweringPass.EnumerateAllOps(ops).Any(o =>
            o is AssignOp a
            && a.Target.Equals("handling", StringComparison.OrdinalIgnoreCase)
            && a.ValueExpr.Equals("skip", StringComparison.OrdinalIgnoreCase));

    private static HashSet<string> BuildDiffuseWritingHelperSet(V4CompiledPlan plan)
    {
        var writers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (plan.Graph.AlbedoOpticsByBakeResource.Count == 0)
        {
            return writers;
        }

        static bool OpsWriteDiffuse(IReadOnlyList<LoweredDrawOp> ops)
        {
            foreach (var op in DrawLoweringPass.EnumerateAllOps(ops))
            {
                if (op is PbTextureSlotOp pb && pb.PbSlotResource.EndsWith(@"\Diffuse", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (op is LegacyTextureSlotOp leg && leg.PsSlotNumber == 3)
                    return true;
            }
            return false;
        }

        foreach (var (name, ops) in plan.LoweredHelperCommandLists)
        {
            if (OpsWriteDiffuse(ops))
            {
                writers.Add(name);
            }
        }

        // Propagate transitively so callers of Diffuse-writing helpers also clear active optics.
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (name, ops) in plan.LoweredHelperCommandLists)
            {
                if (writers.Contains(name)) continue;
                foreach (var op in DrawLoweringPass.EnumerateAllOps(ops))
                {
                    if (op is RunOp r && writers.Contains(r.TargetSection.Trim()))
                    {
                        writers.Add(name);
                        changed = true;
                        break;
                    }
                }
            }
        }

        return writers;
    }

    private static List<LoweredDrawOp> RewriteOpsForAlbedoOptics(
        IReadOnlyList<LoweredDrawOp> ops,
        IReadOnlyDictionary<string, V4AlbedoOpticsBinding> opticsMap,
        HashSet<string> diffuseWritingHelpers,
        Dictionary<string, (V4AlbedoOpticsBinding Binding, string DrawLine, string CsName, bool Cutout)> emittedShaders,
        V4AlbedoOpticsBinding? inheritedOptics = null)
    {
        string GetOrCreateOpticsCs(V4AlbedoOpticsBinding binding, string drawLine, bool cutout)
        {
            var key = $"{binding.EpilogueRelativePath}|{binding.GrazeResourceName}|{binding.FaceResourceName}|{drawLine}|{(cutout ? 1 : 0)}";
            if (!emittedShaders.TryGetValue(key, out var csEntry))
            {
                var csName = cutout
                    ? $"CustomShader_PbAlbedoOpticsCutout_{emittedShaders.Count}"
                    : $"CustomShader_PbAlbedoOptics_{emittedShaders.Count}";
                csEntry = (binding, drawLine, csName, cutout);
                emittedShaders[key] = csEntry;
            }
            return csEntry.CsName;
        }

        var result = new List<LoweredDrawOp>(ops.Count);
        var active = inheritedOptics;

        foreach (var op in ops)
        {
            switch (op)
            {
                case PbTextureSlotOp pb when pb.PbSlotResource.EndsWith(@"\Diffuse", StringComparison.OrdinalIgnoreCase):
                    active = pb.TargetResourceRef is not null && opticsMap.TryGetValue(pb.TargetResourceRef.Trim(), out var pbBind)
                        ? pbBind
                        : null;
                    result.Add(op);
                    break;

                case LegacyTextureSlotOp leg when leg.PsSlotNumber == 3:
                    var legRef = leg.TargetResourceRef.Trim();
                    if (legRef.StartsWith("ref ", StringComparison.OrdinalIgnoreCase))
                    {
                        legRef = legRef[4..].Trim();
                    }
                    active = opticsMap.TryGetValue(legRef, out var legBind) ? legBind : null;
                    result.Add(op);
                    break;

                case RunOp run:
                    if (diffuseWritingHelpers.Contains(run.TargetSection.Trim()))
                    {
                        active = null;
                    }
                    result.Add(op);
                    break;

                case DrawIndexedOp di when active is not null:
                {
                    var drawLine = di.Count is null
                        ? "drawindexed = auto"
                        : $"drawindexed = {di.Count.Value}, {di.Start}, {di.BaseVertex}";
                    var csName = GetOrCreateOpticsCs(active, drawLine, cutout: false);
                    // Only enter caller-scope optics PSO on the actual character color pass;
                    // shadow/depth/outline passes execute the plain native drawindexed directly.
                    result.Add(new IfChainOp([
                        new LoweredIfBranch(
                            $"{Dx12ModService.SharedIsColorPassVarName} == 1",
                            null,
                            [new RunOp(LoweredDrawPhase.Normal, csName)]),
                        new LoweredIfBranch(
                            null,
                            null,
                            [di])
                    ]));
                    break;
                }

                case RfxDrawOp rd when active is not null:
                {
                    var drawLine = rd.Count is null
                        ? "drawindexed = auto"
                        : $"drawindexed = {rd.Count.Value}, {rd.Start}, {rd.BaseVertex}";
                    var mainCsName = GetOrCreateOpticsCs(active, drawLine, cutout: false);
                    var cutoutCsName = GetOrCreateOpticsCs(active, drawLine, cutout: true);

                    var colorPassBody = new List<LoweredDrawOp>();
                    void EmitRfxArgs(List<LoweredDrawOp> dst)
                    {
                        if (rd.Count is null)
                        {
                            dst.Add(new AssignOp(LoweredDrawPhase.Normal, Dx12ModService.SharedRfxAutoVarName, "1"));
                        }
                        else
                        {
                            dst.Add(new AssignOp(LoweredDrawPhase.Normal, Dx12ModService.SharedRfxCountVarName, rd.Count.Value.ToString()));
                            dst.Add(new AssignOp(LoweredDrawPhase.Normal, Dx12ModService.SharedRfxStartVarName, rd.Start.ToString()));
                            if (rd.BaseVertex != 0)
                            {
                                dst.Add(new AssignOp(LoweredDrawPhase.Normal, Dx12ModService.SharedRfxBaseVarName, rd.BaseVertex.ToString()));
                            }
                        }
                    }

                    EmitRfxArgs(colorPassBody);
                    colorPassBody.Add(new RunOp(LoweredDrawPhase.Normal, Dx12ModService.SharedRfxCutoutPrepassCommandListName));
                    colorPassBody.Add(new IfChainOp([
                        new LoweredIfBranch(
                            $"{Dx12ModService.SharedRfxCutoutReadyVarName} == 1",
                            null,
                            [new RunOp(LoweredDrawPhase.Normal, cutoutCsName)]),
                        new LoweredIfBranch(
                            $"{Dx12ModService.SharedRfxCutoutReadyVarName} == 0",
                            null,
                            [new RunOp(LoweredDrawPhase.Normal, mainCsName)])
                    ]));
                    EmitRfxArgs(colorPassBody);
                    colorPassBody.Add(new RunOp(LoweredDrawPhase.Normal, Dx12ModService.SharedRfxGlowPostpassCommandListName));

                    // Gate optics wrapper strictly to the character color pass so shadow,
                    // depth, and outline passes stay on standard RFXDraw with zero extra PSOs.
                    result.Add(new IfChainOp([
                        new LoweredIfBranch(
                            $"{Dx12ModService.SharedIsColorPassVarName} == 1",
                            null,
                            colorPassBody),
                        new LoweredIfBranch(
                            null,
                            null,
                            [rd])
                    ]));
                    break;
                }

                case IfChainOp ic:
                    var newBranches = new List<LoweredIfBranch>(ic.Branches.Count);
                    foreach (var br in ic.Branches)
                    {
                        var newBody = RewriteOpsForAlbedoOptics(br.Body, opticsMap, diffuseWritingHelpers, emittedShaders, active);
                        newBranches.Add(br with { Body = newBody });
                    }
                    result.Add(ic with { Branches = newBranches });
                    break;

                case BorrowedSo0ScopeOp bs:
                    result.Add(bs with { Body = RewriteOpsForAlbedoOptics(bs.Body, opticsMap, diffuseWritingHelpers, emittedShaders, active) });
                    break;

                default:
                    result.Add(op);
                    break;
            }
        }

        return result;
    }

    private static List<LoweredDrawOp> RewriteOpsForInlinePsRabbitFx(
        IReadOnlyList<LoweredDrawOp> ops,
        IReadOnlyDictionary<string, IniSectionNode> inlineSectionsByName,
        Dictionary<string, IniSectionNode> emittedCutoutShaders)
    {
        string GetOrCreateInlineCutoutCs(IniSectionNode mainSec)
        {
            var cutoutName = mainSec.Name + "_Cutout";
            if (!emittedCutoutShaders.ContainsKey(cutoutName))
            {
                var stmts = new List<IniStmtNode>(mainSec.Statements.Count + 2);
                var insertedDepth = false;
                foreach (var st in mainSec.Statements)
                {
                    stmts.Add(st);
                    if (!insertedDepth && st is IniAssignmentStmt a && a.LeftTarget.Equals("scope", StringComparison.OrdinalIgnoreCase))
                    {
                        stmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "depth_func", "equal", CleanTargetExpr: "equal"));
                        stmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "depth_write_mask", "zero", CleanTargetExpr: "zero"));
                        insertedDepth = true;
                    }
                }
                emittedCutoutShaders[cutoutName] = new IniSectionNode(cutoutName, IniSectionKind.CustomShader, 0, 0, stmts);
            }
            return cutoutName;
        }

        var result = new List<LoweredDrawOp>(ops.Count);
        foreach (var op in ops)
        {
            switch (op)
            {
                case IfChainOp ic:
                {
                    var newBranches = new List<LoweredIfBranch>(ic.Branches.Count);
                    foreach (var br in ic.Branches)
                    {
                        newBranches.Add(br with { Body = RewriteOpsForInlinePsRabbitFx(br.Body, inlineSectionsByName, emittedCutoutShaders) });
                    }

                    // If DrawLoweringPass lowered the fallback `else` branch of an inline PS color-pass wrapper into
                    // RfxDrawOp (RabbitFX cutout/glow postpass), wrap the color-pass CustomShader in RFXPrepass + RFXGlowPostpass too!
                    if (newBranches.Count >= 2
                        && newBranches[0].ConditionRaw is not null
                        && newBranches[0].ConditionRaw!.Trim().Equals($"{Dx12ModService.SharedIsColorPassVarName} == 1", StringComparison.OrdinalIgnoreCase)
                        && newBranches[0].Body is [RunOp { TargetSection: var mainCsRaw }]
                        && inlineSectionsByName.TryGetValue(mainCsRaw.Trim(), out var mainSec)
                        && newBranches[^1].ConditionRaw is null
                        && newBranches[^1].Body.OfType<RfxDrawOp>().FirstOrDefault() is { } rd)
                    {
                        var mainCsName = mainSec.Name;
                        var cutoutCsName = GetOrCreateInlineCutoutCs(mainSec);
                        var colorPassBody = new List<LoweredDrawOp>();
                        void EmitRfxArgs(List<LoweredDrawOp> dst)
                        {
                            if (rd.Count is null)
                            {
                                dst.Add(new AssignOp(LoweredDrawPhase.Normal, Dx12ModService.SharedRfxAutoVarName, "1"));
                            }
                            else
                            {
                                dst.Add(new AssignOp(LoweredDrawPhase.Normal, Dx12ModService.SharedRfxCountVarName, rd.Count.Value.ToString()));
                                dst.Add(new AssignOp(LoweredDrawPhase.Normal, Dx12ModService.SharedRfxStartVarName, rd.Start.ToString()));
                                if (rd.BaseVertex != 0)
                                {
                                    dst.Add(new AssignOp(LoweredDrawPhase.Normal, Dx12ModService.SharedRfxBaseVarName, rd.BaseVertex.ToString()));
                                }
                            }
                        }

                        EmitRfxArgs(colorPassBody);
                        colorPassBody.Add(new RunOp(LoweredDrawPhase.Normal, Dx12ModService.SharedRfxCutoutPrepassCommandListName));
                        colorPassBody.Add(new IfChainOp([
                            new LoweredIfBranch(
                                $"{Dx12ModService.SharedRfxCutoutReadyVarName} == 1",
                                null,
                                [new RunOp(LoweredDrawPhase.Normal, cutoutCsName)]),
                            new LoweredIfBranch(
                                $"{Dx12ModService.SharedRfxCutoutReadyVarName} == 0",
                                null,
                                [new RunOp(LoweredDrawPhase.Normal, mainCsName)])
                        ]));
                        EmitRfxArgs(colorPassBody);
                        colorPassBody.Add(new RunOp(LoweredDrawPhase.Normal, Dx12ModService.SharedRfxGlowPostpassCommandListName));
                        newBranches[0] = newBranches[0] with { Body = colorPassBody };
                    }

                    result.Add(ic with { Branches = newBranches });
                    break;
                }

                case BorrowedSo0ScopeOp bs:
                    result.Add(bs with { Body = RewriteOpsForInlinePsRabbitFx(bs.Body, inlineSectionsByName, emittedCutoutShaders) });
                    break;

                default:
                    result.Add(op);
                    break;
            }
        }
        return result;
    }

    private static HashSet<string> BuildValidRunTargets(V4CompiledPlan plan)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CommandListSkinTexture" };
        foreach (var h in plan.ReachableHelperSections) set.Add(h.Name);
        foreach (var ui in plan.UiOverlayShaderSections) set.Add(ui.Name);
        foreach (var cs in plan.BlendCustomShaderSections.Keys) set.Add(cs);
        foreach (var cs in plan.StandaloneCbvPatchSections) set.Add(cs.Name);
        foreach (var cs in plan.StandaloneMorphSections) set.Add(cs.Name);
        foreach (var inlineSec in plan.Graph.EmittedInlinePsShaderSections) set.Add(inlineSec.Name);
        foreach (var sk in plan.MultiPartSkeletonPlans) set.Add(sk.BarrierCommandListName);
        if (plan.ZzmiMergedSkeletonPlan is { } ms)
        {
            set.Add(ms.AssembleSectionName);
            foreach (var d in ms.Donors) set.Add(d.GatherSectionName);
        }
        foreach (var ob in plan.OffscreenBakePlans) set.Add(ob.Source.TriggerCommandListName);
        foreach (var cb in plan.ComputeBakePlans) set.Add(cb.Source.HoistedCommandListName);
        return set;
    }

    private static bool IsKnownRunTarget(string target, HashSet<string> validTargets)
    {
        var t = target.Trim();
        return validTargets.Contains(t)
               || t.StartsWith(@"CommandList\PB\", StringComparison.OrdinalIgnoreCase);
    }

    private static int TryResolveBufferElementByteSize(IReadOnlyDictionary<string, string> props)
    {
        if (props.TryGetValue("stride", out var strideStr) && int.TryParse(strideStr, out var stride) && stride > 0)
        {
            return stride;
        }
        if (!props.TryGetValue("format", out var rawFmt)) return 0;
        var fmt = rawFmt.ToUpperInvariant();
        if (fmt.StartsWith("DXGI_FORMAT_", StringComparison.Ordinal)) fmt = fmt["DXGI_FORMAT_".Length..];

        if (fmt.StartsWith("R32G32B32A32_", StringComparison.Ordinal)) return 16;
        if (fmt.StartsWith("R32G32B32_", StringComparison.Ordinal)) return 12;
        if (fmt.StartsWith("R32G32_", StringComparison.Ordinal) || fmt.StartsWith("R16G16B16A16_", StringComparison.Ordinal)) return 8;
        if (fmt.StartsWith("R32_", StringComparison.Ordinal) || fmt.StartsWith("R16G16_", StringComparison.Ordinal) || fmt.StartsWith("R8G8B8A8_", StringComparison.Ordinal) || fmt.StartsWith("B8G8R8A8_", StringComparison.Ordinal)) return 4;
        if (fmt.StartsWith("R16_", StringComparison.Ordinal) || fmt.StartsWith("R8G8_", StringComparison.Ordinal)) return 2;
        if (fmt.StartsWith("R8_", StringComparison.Ordinal)) return 1;
        return 0;
    }

    private static string FormatSectionTrimmed(IniSectionNode section) =>
        IniParser.FormatSection(section).TrimEnd();

    private static string FormatSectionBodyTrimmed(IniSectionNode section)
    {
        var formatted = IniParser.FormatSection(section).Replace("\r\n", "\n");
        var nl = formatted.IndexOf('\n');
        return nl >= 0 ? formatted[(nl + 1)..].TrimEnd() : string.Empty;
    }
}
