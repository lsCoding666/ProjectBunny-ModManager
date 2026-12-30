using System.Text;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Graph;

namespace ProjectBunny.Core.Services.Converter;

internal static class Dx11ProfileMatcher
{
    /// <summary>
    /// Phase 1 graph-native entry point: consumes <see cref="ModExecutionGraph"/> and
    /// <see cref="V4SemanticAnalysisResult"/> directly without re-parsing INI text,
    /// populating a <see cref="V4CompiledPlan"/> skeleton while preserving exact Phase 0
    /// matching parity via the existing matcher core.
    /// </summary>
    internal static V4CompiledPlan? MatchFromGraph(
        ModExecutionGraph meg,
        V4SemanticAnalysisResult semantics,
        string sourcePath,
        IReadOnlyList<CharacterProfile> candidateProfiles,
        string? characterOverride,
        string? skinOverride,
        IReadOnlyList<IReadOnlyList<string>>? multiPartSkeletonGroupsByVbHash,
        out Dx11MatchedModIr matchedIr)
    {
        var effectiveSkeletonGroups = multiPartSkeletonGroupsByVbHash;
        if (meg.ZzmiMergedSkeletonDonors.Count >= 2)
        {
            var merged = effectiveSkeletonGroups is not null
                ? new List<IReadOnlyList<string>>(effectiveSkeletonGroups)
                : new List<IReadOnlyList<string>>();
            merged.Add(meg.ZzmiMergedSkeletonDonors.Select(d => d.VbDx11Hash).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
            effectiveSkeletonGroups = merged;
        }

        matchedIr = Match(
            meg.Vfs,
            semantics.Frontend,
            sourcePath,
            candidateProfiles,
            characterOverride,
            skinOverride,
            effectiveSkeletonGroups);

        if (matchedIr.SelectedProfile is null || matchedIr.SelectedSkin is null)
        {
            return null;
        }

        var plan = new V4CompiledPlan
        {
            Graph = meg,
            Semantics = semantics,
            LegacyMatch = matchedIr,
            SelectedProfile = matchedIr.SelectedProfile,
            SelectedSkin = matchedIr.SelectedSkin,
            Report = matchedIr.Report
        };

        // Fallback provenance index for IbDrawInfo instances cloned by RedirectPureSo0BorrowedDrawsToProducerPart.
        var fallbackSectionsByIniAndName = new Dictionary<(string Ini, string Name), List<IniSectionNode>>();
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                var key = (doc.SourcePath.ToLowerInvariant(), sec.Name.ToLowerInvariant());
                if (!fallbackSectionsByIniAndName.TryGetValue(key, out var list))
                {
                    list = [];
                    fallbackSectionsByIniAndName[key] = list;
                }
                list.Add(sec);
            }
        }

        IReadOnlyList<IniSectionNode> ResolveDrawSources(IbDrawInfo draw)
        {
            if (semantics.IbDrawSourceSections.TryGetValue(draw, out var exact))
            {
                return exact;
            }
            if (draw.IsSkipOnlyPreSkinProducer)
            {
                return [];
            }
            var key = (draw.SourceIni.ToLowerInvariant(), draw.SectionName.ToLowerInvariant());
            return fallbackSectionsByIniAndName.TryGetValue(key, out var fallback) ? fallback : [];
        }

        IniSectionNode? ResolveVbSource(VbGroupInfo? vg)
        {
            if (vg is null) return null;
            if (semantics.VbGroupSourceSections.TryGetValue(vg, out var exact))
            {
                return exact;
            }
            var key = (vg.SourceIni.ToLowerInvariant(), vg.SectionName.ToLowerInvariant());
            return fallbackSectionsByIniAndName.TryGetValue(key, out var fallback) && fallback.Count > 0
                ? fallback[0]
                : null;
        }

        var preSkinAddedParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (draw, part, range, vg) in matchedIr.MatchedDraws)
        {
            plan.DrawPlans.Add(new CompiledDrawPlan
            {
                SourceSections = ResolveDrawSources(draw),
                TargetPart = part,
                TargetRange = range,
                VbGroup = vg,
                SourceDraw = draw
            });

            if (part.PreSkin is not null && vg is not null && preSkinAddedParts.Add(part.Dx12IbHash))
            {
                plan.PreSkinPlans.Add(new CompiledPreSkinPlan(part, vg, ResolveVbSource(vg)));
            }
        }

        // Attach standalone vanilla-topology PreSkin-only VB overrides (e.g. `[TextureOverrideAugEldHornsBlend]`
        // replacing `vb0` + `vb2` under `DRAW_TYPE == 1` while intentionally keeping the game's vanilla IB and UV `vb1`).
        var drawClaimedPartIbs = plan.DrawPlans
            .Select(d => d.TargetPart.Dx12IbHash)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var usedVbGroups = plan.DrawPlans
            .Where(d => d.VbGroup is not null)
            .Select(d => d.VbGroup!)
            .ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var vg in semantics.Frontend.VbGroups)
        {
            if (usedVbGroups.Contains(vg) || !string.IsNullOrEmpty(vg.TexcoordResource))
            {
                continue;
            }
            var hasPosAndBlend = vg.Variants.Count > 0
                || (!string.IsNullOrEmpty(vg.PositionResource) && !string.IsNullOrEmpty(vg.BlendResource));
            if (!hasPosAndBlend)
            {
                continue;
            }
            var deformPart = plan.SelectedSkin.Parts.FirstOrDefault(p =>
                p.PreSkin is not null
                && !drawClaimedPartIbs.Contains(p.Dx12IbHash)
                && !preSkinAddedParts.Contains(p.Dx12IbHash)
                && GetEffectiveDx11VbHashes(p).Contains(vg.Dx11Hash));
            if (deformPart is not null && preSkinAddedParts.Add(deformPart.Dx12IbHash))
            {
                plan.PreSkinPlans.Add(new CompiledPreSkinPlan(deformPart, vg, ResolveVbSource(vg)));
            }
        }

        foreach (var (ov, part, targetSlot) in matchedIr.MatchedPureTextures)
        {
            IniSectionNode? srcSec = null;
            if (!semantics.PureTexSourceSections.TryGetValue(ov, out srcSec))
            {
                var key = (ov.SourceIni.ToLowerInvariant(), ov.SectionName.ToLowerInvariant());
                if (fallbackSectionsByIniAndName.TryGetValue(key, out var fallback) && fallback.Count > 0)
                {
                    srcSec = fallback[0];
                }
            }
            plan.PureTexPlans.Add(new CompiledPureTexPlan(srcSec, ov, part, targetSlot));
        }

        plan.PresentSections.AddRange(semantics.PresentSections);
        plan.KeySections.AddRange(semantics.KeySections);

        var seenGlobals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var constSec in semantics.ConstantsSections)
        {
            foreach (var stmt in constSec.Statements)
            {
                if (stmt is IniVarDeclStmt vd && vd.IsGlobal)
                {
                    if (seenGlobals.Add(vd.VariableName))
                    {
                        plan.MergedConstantsStmts.Add(stmt);
                    }
                }
                else
                {
                    plan.MergedConstantsStmts.Add(stmt);
                }
            }
        }

        foreach (var resName in meg.Resources.Keys)
        {
            plan.LiveResourceNames.Add(resName);
        }

        return plan;
    }

    public static Dx11MatchedModIr Match(
        ModSourceVfs vfs,
        Dx11FrontendIr frontend,
        string sourcePath,
        IReadOnlyList<CharacterProfile> candidateProfiles,
        string? characterOverride,
        string? skinOverride,
        IReadOnlyList<IReadOnlyList<string>>? multiPartSkeletonGroupsByVbHash = null)
    {
        var blockers = frontend.Blockers.ToList();
        var warnings = frontend.Warnings.ToList();

        if (!frontend.HasActiveInis)
        {
            return new Dx11MatchedModIr(
                new AutoConvertPreflightReport(AutoConvertReadiness.NeedsManualOrAi, sourcePath, null, 0, 0, 0, false, blockers, warnings, []),
                [], null, null, [], [], [], frontend.ShapeKeyPipelines, frontend.StrippedSectionNames);
        }

        if (frontend.AnyDx12)
        {
            return new Dx11MatchedModIr(
                new AutoConvertPreflightReport(AutoConvertReadiness.AlreadyDx12, sourcePath, null, 0, 0, 0, false, ["已是 DX12 Mod"], [], []),
                frontend.Inis, null, null, [], [], [], frontend.ShapeKeyPipelines, frontend.StrippedSectionNames);
        }

        var docs = frontend.Inis;
        var vbGroups = frontend.VbGroups;
        var texcoordByHash = frontend.TexcoordByHash;
        var vlrByStem = frontend.VlrByStem;
        var ibDraws = frontend.IbDraws;
        var pureTexOverrides = frontend.PureTexOverrides;
        var allClassicTexByHash = frontend.AllClassicTexByHash;
        var attachedClassicXxmiCount = frontend.AttachedClassicXxmiCount;
        var hasAnyZzmiTextureSlot = frontend.HasAnyZzmiTextureSlot;
        var resourcesByKey = frontend.ResourcesByKey;

        // Pre-link INI sibling VbGroupInfo per draw so MatchDrawToSkin can use Blend/Texcoord/VLR DX11 hashes even on brand-new profiles!
        var iniSiblingVbByDraw = new Dictionary<IbDrawInfo, HashSet<string>>();
        foreach (var d in ibDraws)
        {
            var iniVg = TryFindIniSiblingVbGroup(d, vbGroups);
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (iniVg is not null)
            {
                if (!string.IsNullOrWhiteSpace(iniVg.Dx11Hash)) set.Add(iniVg.Dx11Hash);
                if (!string.IsNullOrWhiteSpace(iniVg.TexcoordDx11Hash)) set.Add(iniVg.TexcoordDx11Hash);
                if (!string.IsNullOrWhiteSpace(iniVg.VlrDx11Hash)) set.Add(iniVg.VlrDx11Hash);
            }
            var drawStem = Dx11IniSyntax.ExtractMeshStem(d.SectionName);
            if (!string.IsNullOrEmpty(drawStem) && vlrByStem.TryGetValue((d.SourceIni, drawStem.ToLowerInvariant()), out var directVlr))
            {
                set.Add(directVlr);
            }
            if (set.Count > 0)
            {
                iniSiblingVbByDraw[d] = set;
            }
        }

        // Precompute sibling first_index sets per DX11 IB hash so geometric subpart fingerprints can both
        // uniquely identify auto-labeled parts (e.g. Part3 with {0, 17364}) and prevent mis-mapping onto 1-subpart parts.
        var siblingFirstIndicesByHash = ibDraws
            .GroupBy(d => d.Dx11Hash, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.Select(d => d.FirstIndex).Distinct().ToHashSet(),
                StringComparer.OrdinalIgnoreCase);

        var hintedCharIds = DetectCharacterHints(sourcePath, docs, ibDraws, candidateProfiles, characterOverride);
        var hintedSkinTokens = ExtractHintTokens(sourcePath, docs);

        // Pre-index exact DX11 IB hash ownership across all candidate (Profile, Skin) pairs so an IB hash
        // that explicitly belongs to another skin or character (e.g. paid skin Body `02d8a2cb` in a dual-skin mod,
        // or Drekina/Eldreda IBs in a Sunbringer 3-in-1 mod) never fuzzy-collides onto an unrelated part (e.g. Hair)
        // in the primary skin.
        var exactIbOwners = new Dictionary<string, HashSet<(string CharId, string SkinId)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var prof in candidateProfiles)
        {
            foreach (var skin in prof.Skins)
            {
                foreach (var part in skin.Parts)
                {
                    if (part.KnownDx11Hashes is null) continue;
                    foreach (var h in part.KnownDx11Hashes)
                    {
                        if (string.IsNullOrWhiteSpace(h)) continue;
                        if (!exactIbOwners.TryGetValue(h, out var ownerSet))
                        {
                            ownerSet = [];
                            exactIbOwners[h] = ownerSet;
                        }
                        ownerSet.Add((prof.Id.ToLowerInvariant(), skin.SkinId.ToLowerInvariant()));
                    }
                }
            }
        }

        CharacterProfile? bestProfile = null;
        CharacterSkinProfile? bestSkin = null;
        List<(IbDrawInfo Draw, CharacterPartProfile Part, PartDrawRange Range, VbGroupInfo? VbGroup)> bestMatches = [];
        List<(PureTexOverrideInfo Override, CharacterPartProfile Part, string? TargetSlot)> bestPureTex = [];
        var bestScore = 0;

        foreach (var prof in candidateProfiles)
        {
            var isCharHinted = hintedCharIds.Contains(prof.Id);
            foreach (var skin in prof.Skins)
            {
                if (!string.IsNullOrWhiteSpace(skinOverride)
                    && !skin.SkinId.Equals(skinOverride, StringComparison.OrdinalIgnoreCase)
                    && !skin.DisplayName.Equals(skinOverride, StringComparison.OrdinalIgnoreCase)
                    && !skin.Aliases.Any(a => a.Equals(skinOverride, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var score = 0;
                var curMatches = new List<(IbDrawInfo Draw, CharacterPartProfile Part, PartDrawRange Range, VbGroupInfo? VbGroup)>();
                var curPureTex = new List<(PureTexOverrideInfo Override, CharacterPartProfile Part, string? TargetSlot)>();

                foreach (var draw in ibDraws)
                {
                    if (!draw.IsNullIb
                        && exactIbOwners.TryGetValue(draw.Dx11Hash, out var owners)
                        && !owners.Contains((prof.Id.ToLowerInvariant(), skin.SkinId.ToLowerInvariant())))
                    {
                        continue;
                    }
                    siblingFirstIndicesByHash.TryGetValue(draw.Dx11Hash, out var siblingFirsts);
                    iniSiblingVbByDraw.TryGetValue(draw, out var candidateVbHashes);
                    var match = MatchDrawToSkin(draw, skin, isCharHinted, siblingFirsts, candidateVbHashes);
                    if (match is null) continue;
                    score += match.Value.Score;
                    var vg = ResolveVbGroup(draw, match.Value.Part, vbGroups, texcoordByHash, skin);
                    curMatches.Add((draw, match.Value.Part, match.Value.Range, vg));
                }

                RedirectPureSo0BorrowedDrawsToProducerPart(curMatches, vbGroups, texcoordByHash, skin);

                var replacedPartIbs = curMatches
                    .Where(m => !m.Draw.IsNullIb && !string.IsNullOrEmpty(m.Draw.IndexResource))
                    .Select(m => m.Part.Dx12IbHash)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var exactMatchedPurePartIbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var unmatchedPureTex = new List<PureTexOverrideInfo>();

                foreach (var pt in pureTexOverrides)
                {
                    // Classic XXMI `CommandListSkinTexture` IB-trigger group followed by a shared `this =` texture override
                    // (e.g. `[TextureOverrideFaceIB]` + `[TextureOverrideEllen.HeadA.Diffuse.1024]`, or 3 hair IB triggers
                    // `[TextureOverridehairIB/2/3]` sharing one `[TextureOverridehair]`): distribute to ALL matched IB parts
                    // unless `pt.Dx11Hash` explicitly belongs to a disjoint part's KnownDx11TextureHashes.
                    if (!pt.IsSkipOnly && !pt.IsFlagOnly && pt.AssociatedSkinTextureIbHashes is { Count: > 0 })
                    {
                        var assocParts = new List<CharacterPartProfile>();
                        var seenAssocIbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var ibH in pt.AssociatedSkinTextureIbHashes)
                        {
                            var ap = skin.Parts.FirstOrDefault(p =>
                                !replacedPartIbs.Contains(p.Dx12IbHash)
                                && p.KnownDx11Hashes is not null
                                && p.KnownDx11Hashes.Any(h => h.Equals(ibH, StringComparison.OrdinalIgnoreCase)));
                            if (ap is not null && seenAssocIbs.Add(ap.Dx12IbHash))
                            {
                                assocParts.Add(ap);
                            }
                        }

                        if (assocParts.Count > 0)
                        {
                            var exactSlotByPartIb = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            var hasDisjointExactTexMatch = false;
                            foreach (var candidatePart in skin.Parts)
                            {
                                if (candidatePart.KnownDx11TextureHashes is null) continue;
                                foreach (var (slotKey, hashes) in candidatePart.KnownDx11TextureHashes)
                                {
                                    if (hashes.Any(h => h.Equals(pt.Dx11Hash, StringComparison.OrdinalIgnoreCase)))
                                    {
                                        if (seenAssocIbs.Contains(candidatePart.Dx12IbHash))
                                        {
                                            exactSlotByPartIb.TryAdd(candidatePart.Dx12IbHash, slotKey);
                                        }
                                        else
                                        {
                                            hasDisjointExactTexMatch = true;
                                        }
                                        break;
                                    }
                                }
                            }

                            if (!hasDisjointExactTexMatch || exactSlotByPartIb.Count > 0)
                            {
                                var attachedAny = false;
                                foreach (var ap in assocParts)
                                {
                                    var hasExact = exactSlotByPartIb.TryGetValue(ap.Dx12IbHash, out var exactS);
                                    if (!hasExact && HeuristicTexSectionConflictsWithPart(pt.SectionName, ap.PartId))
                                    {
                                        continue;
                                    }
                                    // Face/EyeBrows never share a diffuse atlas with other IB parts. When an author
                                    // stacks multiple `CommandListSkinTexture` IB triggers (e.g. FaceIB + Umbrella S1/S2/S3IB)
                                    // before an uncatalogued `this =` override (e.g. `[TextureOverrideS]`), require either
                                    // an exact texture-hash match or an explicit Face/Head/Makeup token before attaching to Face.
                                    if (!hasExact
                                        && pt.AssociatedSkinTextureIbHashes.Count > 1
                                        && (ap.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase)
                                            || ap.PartId.Equals("EyeBrows", StringComparison.OrdinalIgnoreCase))
                                        && !Regex.IsMatch(pt.SectionName, @"(?:Face|Head|Makeup|Eye|Brow|Mouth|Pupil|Iris)", RegexOptions.IgnoreCase)
                                        && !Regex.IsMatch(pt.Body, @"(?:Face|Head|Makeup|Eye|Brow|Mouth|Pupil|Iris)", RegexOptions.IgnoreCase))
                                    {
                                        continue;
                                    }
                                    var apSlot = hasExact
                                        ? exactS
                                        : InferTextureSlotFromSectionName(pt.SectionName, ap.TextureSlotMap);
                                    exactMatchedPurePartIbs.Add(ap.Dx12IbHash);
                                    score += 3;
                                    curPureTex.Add((pt, ap, apSlot));
                                    attachedAny = true;
                                }
                                if (attachedAny)
                                {
                                    continue;
                                }
                            }
                        }
                    }

                    string? targetSlot = null;
                    var isAdditiveRfx = !pt.IsSkipOnly && !pt.IsFlagOnly && IsAdditiveRabbitFxOverlay(pt.Body);
                    var part = skin.Parts.FirstOrDefault(p =>
                        p.KnownDx11Hashes is not null
                        && p.KnownDx11Hashes.Any(h => h.Equals(pt.Dx11Hash, StringComparison.OrdinalIgnoreCase)));
                    var matchedViaIbHash = part is not null;

                    if (part is null && pt.IsSkipOnly)
                    {
                        part = skin.Parts.FirstOrDefault(p =>
                            (p.KnownDx11VbHashes is not null
                             && p.KnownDx11VbHashes.Any(h => h.Equals(pt.Dx11Hash, StringComparison.OrdinalIgnoreCase)))
                            || (p.KnownDx11TextureHashes is not null
                                && p.KnownDx11TextureHashes.Values.Any(hashes =>
                                    hashes.Any(h => h.Equals(pt.Dx11Hash, StringComparison.OrdinalIgnoreCase)))));
                    }

                    if (part is null && !pt.IsSkipOnly && !pt.IsFlagOnly)
                    {
                        if (isAdditiveRfx)
                        {
                            // Additive RabbitFX overlays (e.g. separate `MiyabiFX.ini` hooking `09a2bbd1` Diffuse hash or
                            // `bc586fd9` VB hash without `this =`) attach onto 3D-replaced parts via exact sibling texture hash,
                            // KnownDx11TextureHashes, or KnownDx11VbHashes.
                            part = curMatches
                                .FirstOrDefault(m => m.Draw.SiblingTextures is { Count: > 0 }
                                    && m.Draw.SiblingTextures.Any(t =>
                                        !string.IsNullOrWhiteSpace(t.Dx11TexHash)
                                        && t.Dx11TexHash.Equals(pt.Dx11Hash, StringComparison.OrdinalIgnoreCase)))
                                .Part;

                            part ??= skin.Parts.FirstOrDefault(p =>
                                p.KnownDx11TextureHashes is not null
                                && p.KnownDx11TextureHashes.Values.Any(hashes =>
                                    hashes.Any(h => h.Equals(pt.Dx11Hash, StringComparison.OrdinalIgnoreCase))));

                            part ??= skin.Parts.FirstOrDefault(p =>
                                p.KnownDx11VbHashes is not null
                                && p.KnownDx11VbHashes.Any(h => h.Equals(pt.Dx11Hash, StringComparison.OrdinalIgnoreCase)));
                        }
                        else
                        {
                            foreach (var candidatePart in skin.Parts)
                            {
                                if (replacedPartIbs.Contains(candidatePart.Dx12IbHash)) continue;
                                if (candidatePart.KnownDx11TextureHashes is null) continue;
                                foreach (var (slotKey, hashes) in candidatePart.KnownDx11TextureHashes)
                                {
                                    if (hashes.Any(h => h.Equals(pt.Dx11Hash, StringComparison.OrdinalIgnoreCase)))
                                    {
                                        part = candidatePart;
                                        targetSlot = slotKey;
                                        break;
                                    }
                                }
                                if (part is not null) break;
                            }
                        }
                    }

                    if (part is not null)
                    {
                        var effectivePt = pt;
                        if (matchedViaIbHash && !pt.IsSkipOnly && !pt.IsFlagOnly && Dx11IniSyntax.IsPureNullTextureHideBody(pt.Body))
                        {
                            // Pure `this = null` effect/mesh hide section matched to a DX12 IB/VFX part (e.g. SleevesGlow dda74123):
                            // emit native DX12 draw skip (`handling = skip`) rather than `Resource\PB\Diffuse = ref null`.
                            effectivePt = pt with
                            {
                                Body = Dx11IniSyntax.RewritePureNullTextureHideToHandlingSkip(pt.Body),
                                IsSkipOnly = true
                            };
                        }
                        else if (!isAdditiveRfx)
                        {
                            targetSlot ??= InferTextureSlotFromSectionName(pt.SectionName, part.TextureSlotMap);
                        }

                        exactMatchedPurePartIbs.Add(part.Dx12IbHash);
                        score += 3;
                        curPureTex.Add((effectivePt, part, targetSlot));
                    }
                    else
                    {
                        unmatchedPureTex.Add(pt);
                    }
                }

                if (isCharHinted && unmatchedPureTex.Count > 0)
                {
                    foreach (var pt in unmatchedPureTex)
                    {
                        // Never let an unverified 0-hash semantic fallback skip an entire mesh or bind `this = null` onto a character part.
                        if (pt.IsSkipOnly || pt.IsFlagOnly || Dx11IniSyntax.IsPureNullTextureHideBody(pt.Body)) continue;
                        var sem = ExtractSemanticPartFromSection(pt.SectionName);
                        if (sem is null) continue;
                        var part = skin.Parts.FirstOrDefault(p =>
                            p.PartId.Equals(sem.Value.CanonicalPart, StringComparison.OrdinalIgnoreCase));
                        if (part is null) continue;
                        // Never let a 0-hash semantic fallback hijack a part that already has an exact-hash pure-tex or 3D mesh match.
                        if (exactMatchedPurePartIbs.Contains(part.Dx12IbHash) || replacedPartIbs.Contains(part.Dx12IbHash)) continue;
                        var targetSlot = InferTextureSlotFromSectionName(pt.SectionName, part.TextureSlotMap);
                        score += 3;
                        curPureTex.Add((pt, part, targetSlot));
                    }
                }

                if (curMatches.Count > 0 || curPureTex.Count > 0)
                {
                    if (isCharHinted) score += 2;
                    var explicitSkinMentioned = !skin.SkinId.Equals("default", StringComparison.OrdinalIgnoreCase)
                        && (hintedSkinTokens.Contains(skin.SkinId) || hintedSkinTokens.Contains(skin.DisplayName));
                    if (explicitSkinMentioned)
                    {
                        score += 4;
                    }
                    else if (skin.SkinId.Equals("default", StringComparison.OrdinalIgnoreCase))
                    {
                        score += 1;
                    }
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestProfile = prof;
                    bestSkin = skin;
                    bestMatches = curMatches;
                    bestPureTex = curPureTex;
                }
            }
        }

        if (bestProfile is null || bestSkin is null || (ibDraws.Count > 0 ? bestMatches.Count == 0 : bestPureTex.Count == 0))
        {
            var isPureRabbitFx = ibDraws.Count == 0
                && pureTexOverrides.Count == 0
                && docs.Any(d => Regex.IsMatch(d.RawText, @"\bRabbitFX\b", RegexOptions.IgnoreCase));
            if (isPureRabbitFx)
            {
                blockers.Add("该 Mod 为纯旧版 DX11 贴图哈希 RabbitFX 发光补丁（不含 3D 网格模型，且目标贴图哈希尚未收录至角色指纹库），暂无法自动跨代定位目标材质。");
            }
            else if (bestMatches.Count == 0)
            {
                blockers.Add("未命中内置角色皮肤指纹库（可能是尚未收录的新角色或新官方皮肤），需抓帧或使用 AI 移植。");
            }
            if (bestProfile is null || bestSkin is null || bestMatches.Count == 0)
            {
                if (blockers.Count == 0)
                {
                    blockers.Add("未命中内置角色皮肤指纹库（可能是尚未收录的新角色或新官方皮肤），需抓帧或使用 AI 移植。");
                }
                return new Dx11MatchedModIr(
                    new AutoConvertPreflightReport(AutoConvertReadiness.NeedsManualOrAi, sourcePath, null, 0, ibDraws.Count, pureTexOverrides.Count, frontend.HasCustomHlsl, blockers, warnings, []),
                    docs, null, null, [], [], [], frontend.ShapeKeyPipelines, frontend.StrippedSectionNames, frontend.LiveMorphPipelines, frontend.TextureComputeShaders, frontend.IbWrapperHasDrawAutoHashes, frontend.IbWrapperHasUnconditionalSkipHashes);
            }
        }

        // Multi-Target Composite Merge:
        // When a single mod bundles multiple skins of the same character (e.g. Astra Yao default + paid skin)
        // or multiple characters (e.g. Sunbringer 3-in-1: Eldreda + Drekina + Lindverne), absorb remaining
        // unmatched draws that EXACTLY match KnownDx11Hashes of additional (Profile, Skin) targets without
        // colliding on already-claimed Dx12IbHashes, disambiguating duplicate PartIds cleanly.
        var primarySkinDx12Ibs = bestSkin.Parts
            .Select(p => p.Dx12IbHash)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var additionalTargets = new List<MatchedSkinTarget>();
        if (string.IsNullOrWhiteSpace(characterOverride) && string.IsNullOrWhiteSpace(skinOverride))
        {
            var matchedDrawSet = bestMatches
                .Select(m => m.Draw)
                .ToHashSet(ReferenceEqualityComparer.Instance);
            var claimedDx12Ibs = bestMatches
                .Select(m => m.Part.Dx12IbHash)
                .Concat(bestPureTex.Select(p => p.Part.Dx12IbHash))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var usedPartIds = bestSkin.Parts
                .Select(p => p.PartId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var compositeParts = new List<CharacterPartProfile>(bestSkin.Parts);
            var mergedShaders = bestSkin.ShaderFilters is not null
                ? new List<CharacterShaderFilterProfile>(bestSkin.ShaderFilters)
                : new List<CharacterShaderFilterProfile>();
            var seenShaderHashes = mergedShaders
                .Select(s => s.ShaderHash)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var remainingDraws = ibDraws.Where(d => !matchedDrawSet.Contains(d) && !d.IsNullIb).ToList();
            if (remainingDraws.Count > 0)
            {
                var orderedExtras = candidateProfiles
                    .SelectMany(p => p.Skins.Select(s => (Profile: p, Skin: s)))
                    .Where(t => !(t.Profile.Id.Equals(bestProfile.Id, StringComparison.OrdinalIgnoreCase)
                                  && t.Skin.SkinId.Equals(bestSkin.SkinId, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(t => t.Profile.Id.Equals(bestProfile.Id, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                    .ToList();

                var sameCharExtraCount = 1;
                foreach (var (extraProf, extraSkin) in orderedExtras)
                {
                    if (remainingDraws.Count == 0) break;

                    var isSameChar = extraProf.Id.Equals(bestProfile.Id, StringComparison.OrdinalIgnoreCase);
                    var extraHits = new List<(IbDrawInfo Draw, CharacterPartProfile Part, PartDrawRange Range)>();
                    foreach (var draw in remainingDraws)
                    {
                        var exactPart = extraSkin.Parts.FirstOrDefault(p =>
                            !claimedDx12Ibs.Contains(p.Dx12IbHash)
                            && p.KnownDx11Hashes is not null
                            && p.KnownDx11Hashes.Any(h => h.Equals(draw.Dx11Hash, StringComparison.OrdinalIgnoreCase)));
                        if (exactPart is null) continue;

                        PartDrawRange? exactRange = null;
                        if (draw.IndexCount.HasValue)
                        {
                            exactRange = exactPart.Ranges.FirstOrDefault(r =>
                                r.FirstIndex == draw.FirstIndex && r.IndexCount == draw.IndexCount.Value);
                        }
                        exactRange ??= exactPart.Ranges.FirstOrDefault(r => r.FirstIndex == draw.FirstIndex);
                        if (exactRange is null && exactPart.Ranges.Count > 0)
                        {
                            var sem = ExtractSemanticPartFromSection(draw.SectionName);
                            exactRange = sem is not null && sem.Value.SubpartIndex < exactPart.Ranges.Count
                                ? exactPart.Ranges[sem.Value.SubpartIndex]
                                : exactPart.Ranges[0];
                        }
                        if (exactRange is null) continue;
                        extraHits.Add((draw, exactPart, exactRange));
                    }

                    if (extraHits.Count == 0) continue;
                    // For cross-character absorption, require at least one real mesh draw (with custom IB or PreSkin)
                    // to prevent accidentally absorbing an unrelated character from a lone incidental hash.
                    if (!isSameChar && !extraHits.Any(h => !string.IsNullOrEmpty(h.Draw.IndexResource) || h.Part.PreSkin is not null))
                    {
                        continue;
                    }

                    string prefix;
                    if (isSameChar)
                    {
                        sameCharExtraCount++;
                        prefix = $"S{sameCharExtraCount}";
                    }
                    else
                    {
                        var safeId = Regex.Replace(extraProf.Id, @"[^A-Za-z0-9]+", "_").Trim('_');
                        prefix = string.IsNullOrEmpty(safeId) ? $"C{additionalTargets.Count + 2}" : safeId;
                    }

                    var clonedByOrigIb = new Dictionary<string, CharacterPartProfile>(StringComparer.OrdinalIgnoreCase);
                    var extraPartMatches = new List<(IbDrawInfo Draw, CharacterPartProfile Part, PartDrawRange Range, VbGroupInfo? VbGroup)>();
                    foreach (var (draw, origPart, range) in extraHits)
                    {
                        if (!clonedByOrigIb.TryGetValue(origPart.Dx12IbHash, out var effectivePart))
                        {
                            var desiredPartId = (!isSameChar || usedPartIds.Contains(origPart.PartId))
                                ? $"{prefix}_{origPart.PartId}"
                                : origPart.PartId;
                            while (!usedPartIds.Add(desiredPartId))
                            {
                                desiredPartId = $"{desiredPartId}_x";
                            }
                            effectivePart = origPart with { PartId = desiredPartId };
                            clonedByOrigIb[origPart.Dx12IbHash] = effectivePart;
                            compositeParts.Add(effectivePart);
                            claimedDx12Ibs.Add(effectivePart.Dx12IbHash);
                        }

                        var vg = ResolveVbGroup(draw, effectivePart, vbGroups, texcoordByHash, extraSkin);
                        extraPartMatches.Add((draw, effectivePart, range, vg));
                        matchedDrawSet.Add(draw);
                    }

                    RedirectPureSo0BorrowedDrawsToProducerPart(extraPartMatches, vbGroups, texcoordByHash, extraSkin);
                    bestMatches.AddRange(extraPartMatches);
                    remainingDraws.RemoveAll(matchedDrawSet.Contains);

                    // Also absorb exact-hash PureTex overrides belonging exclusively to this additional skin's unclaimed parts.
                    var extraMatchedPtSet = bestPureTex.Select(p => p.Override).ToHashSet(ReferenceEqualityComparer.Instance);
                    foreach (var pt in pureTexOverrides)
                    {
                        if (extraMatchedPtSet.Contains(pt)) continue;
                        var ptPart = extraSkin.Parts.FirstOrDefault(p =>
                            !claimedDx12Ibs.Contains(p.Dx12IbHash)
                            && ((p.KnownDx11Hashes?.Any(h => h.Equals(pt.Dx11Hash, StringComparison.OrdinalIgnoreCase)) == true)
                                || (p.KnownDx11TextureHashes?.Values.Any(hs => hs.Any(h => h.Equals(pt.Dx11Hash, StringComparison.OrdinalIgnoreCase))) == true)));
                        if (ptPart is null) continue;
                        if (!clonedByOrigIb.TryGetValue(ptPart.Dx12IbHash, out var effectivePtPart))
                        {
                            var desiredPartId = (!isSameChar || usedPartIds.Contains(ptPart.PartId))
                                ? $"{prefix}_{ptPart.PartId}"
                                : ptPart.PartId;
                            while (!usedPartIds.Add(desiredPartId))
                            {
                                desiredPartId = $"{desiredPartId}_x";
                            }
                            effectivePtPart = ptPart with { PartId = desiredPartId };
                            clonedByOrigIb[ptPart.Dx12IbHash] = effectivePtPart;
                            compositeParts.Add(effectivePtPart);
                            claimedDx12Ibs.Add(effectivePtPart.Dx12IbHash);
                        }
                        string? slot = null;
                        if (ptPart.KnownDx11TextureHashes is not null)
                        {
                            foreach (var (sKey, sHashes) in ptPart.KnownDx11TextureHashes)
                            {
                                if (sHashes.Any(h => h.Equals(pt.Dx11Hash, StringComparison.OrdinalIgnoreCase)))
                                {
                                    slot = sKey;
                                    break;
                                }
                            }
                        }
                        slot ??= InferTextureSlotFromSectionName(pt.SectionName, effectivePtPart.TextureSlotMap);
                        bestPureTex.Add((pt, effectivePtPart, slot));
                        extraMatchedPtSet.Add(pt);
                    }

                    if (extraSkin.ShaderFilters is not null)
                    {
                        foreach (var so in extraSkin.ShaderFilters)
                        {
                            if (seenShaderHashes.Add(so.ShaderHash))
                            {
                                mergedShaders.Add(so);
                            }
                        }
                    }

                    additionalTargets.Add(new MatchedSkinTarget(extraProf, extraSkin, prefix));
                }

                if (additionalTargets.Count > 0)
                {
                    bestSkin = bestSkin with
                    {
                        Parts = compositeParts,
                        ShaderFilters = mergedShaders.Count > 0 ? mergedShaders : bestSkin.ShaderFilters
                    };
                }
            }
        }

        // Phase 2.4: Deterministic MaterialGroup sibling-texture inheritance for multi-material IBs.
        // When a CharacterPartProfile annotates PartDrawRange.MaterialGroup (e.g. YiXuan BodyB & BodyC both
        // sharing vanilla ps-t3 under "BodyB"), propagate sibling textures strictly within each MaterialGroup
        // so subparts without explicit texture overrides inherit their exact shared material instead of
        // blindly guessing BodyA or falling back to an arbitrary KnownDx11TextureHashes entry.
        foreach (var matGrp in bestMatches
                     .Where(m => !m.Draw.IsNullIb && !string.IsNullOrWhiteSpace(m.Range.MaterialGroup))
                     .GroupBy(m => (
                         m.Draw.SourceIni,
                         PartIb: m.Part.Dx12IbHash.ToLowerInvariant(),
                         Group: m.Range.MaterialGroup!.Trim().ToLowerInvariant())))
        {
            var groupDraws = matGrp.ToList();
            if (groupDraws.Count < 2) continue;

            var slotKinds = groupDraws
                .Where(m => m.Draw.SiblingTextures is { Count: > 0 })
                .SelectMany(m => m.Draw.SiblingTextures!.Select(t => t.SlotKind))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var slotKind in slotKinds)
            {
                var provider = groupDraws.FirstOrDefault(m =>
                    m.Draw.SiblingTextures is not null
                    && m.Draw.SiblingTextures.Any(t => t.SlotKind.Equals(slotKind, StringComparison.OrdinalIgnoreCase)));
                if (provider.Draw?.SiblingTextures is null) continue;

                var entries = provider.Draw.SiblingTextures
                    .Where(t => t.SlotKind.Equals(slotKind, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                foreach (var target in groupDraws)
                {
                    if (ReferenceEquals(target.Draw, provider.Draw) || target.Draw.SiblingTextures is null) continue;
                    var normTargetSlots = Dx11IniSyntax.CollectBoundPsSlots(target.Draw.Body, target.Part.TextureSlotMap);
                    var normSlot = Dx11IniSyntax.ResolveTextureSlot(slotKind, target.Part.TextureSlotMap);
                    if (normTargetSlots.Contains(normSlot)
                        || target.Draw.SiblingTextures.Any(t => t.SlotKind.Equals(slotKind, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    foreach (var entry in entries)
                    {
                        target.Draw.SiblingTextures.Add(entry);
                    }
                }
            }
        }

        // Build shared-atlas equivalence groups within this skin: non-Face parts whose `KnownDx11TextureHashes`
        // overlap on any primary atlas slot (ps-t3 Diffuse / ps-t5 LightMap / ps-t6 MaterialMap, excluding global ps-t2)
        // share the same UV texture atlas in-game (e.g. Evelyn Hair/Part3/Part4/Part5, Body/Part6).
        var atlasGroupByPartId = BuildSharedAtlasGroups(bestSkin);

        static HashSet<string> CollectAlreadyBoundSlots(IbDrawInfo d, CharacterPartProfile p, VbGroupInfo? v)
        {
            var bound = Dx11IniSyntax.CollectBoundPsSlots(d.Body, p.TextureSlotMap);
            if (d.SiblingTextures is not null)
            {
                foreach (var (sk, _, _) in d.SiblingTextures)
                {
                    bound.Add(Dx11IniSyntax.ResolveTextureSlot(sk, p.TextureSlotMap));
                }
            }
            if (v?.ExtraTextureBindings is not null)
            {
                foreach (var (sn, _) in v.ExtraTextureBindings)
                {
                    bound.Add($"ps-t{sn}");
                }
            }
            return bound;
        }

        static string NormalizeClassicTexBody(string body) =>
            Regex.Replace(
                Regex.Replace(
                    body,
                    @"^[ \t]*(?:hash|filter_index|match_priority)[ \t]*=[^\r\n]*|;[^\r\n]*",
                    string.Empty,
                    RegexOptions.Multiline | RegexOptions.IgnoreCase),
                @"\s+",
                " ").Trim();

        static List<string> DistinctNormalizedBodies(IEnumerable<string> hashes, Dictionary<string, string> bodies) =>
            hashes
                .Select(h => NormalizeClassicTexBody(bodies[h]))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        static bool BodyMatchesSlotSemantics(string normSlot, string body) =>
            normSlot.ToLowerInvariant() switch
            {
                "ps-t5" => Regex.IsMatch(body, @"(?<!High)(?:LightMap|LMap)\b", RegexOptions.IgnoreCase)
                           && !Regex.IsMatch(body, @"(?:HighLightMap|MaterialMap|HMap|NormalMap)\b", RegexOptions.IgnoreCase),
                "ps-t6" => Regex.IsMatch(body, @"(?:MaterialMap|HighLightMap|HMap)\b", RegexOptions.IgnoreCase)
                           && !Regex.IsMatch(body, @"(?<!High)(?:LightMap|LMap)|NormalMap\b", RegexOptions.IgnoreCase),
                "ps-t4" => Regex.IsMatch(body, @"(?:NormalMap|NMap)\b", RegexOptions.IgnoreCase),
                "ps-t3" => Regex.IsMatch(body, @"(?:Diffuse|TieTu)\b", RegexOptions.IgnoreCase)
                           && !Regex.IsMatch(body, @"(?:LightMap|LMap|HighLightMap|MaterialMap|HMap|NormalMap)\b", RegexOptions.IgnoreCase),
                _ => false
            };

        static bool IsStrictlyConditionalThisOverride(string body)
        {
            var depth = 0;
            var hasConditionalThis = false;
            foreach (var rawLine in body.Split(['\r', '\n']))
            {
                var line = rawLine.Split(';')[0].Trim();
                if (string.IsNullOrEmpty(line)) continue;
                if (Regex.IsMatch(line, @"^if\b", RegexOptions.IgnoreCase)) { depth++; continue; }
                if (Regex.IsMatch(line, @"^endif\b", RegexOptions.IgnoreCase)) { if (depth > 0) depth--; continue; }
                if (Regex.IsMatch(line, @"^(?:else\s+if|elif|else)\b", RegexOptions.IgnoreCase)) continue;
                if (Regex.IsMatch(line, @"^this[ \t]*=", RegexOptions.IgnoreCase))
                {
                    if (depth == 0) return false;
                    hasConditionalThis = true;
                }
            }
            return hasConditionalThis;
        }

        // Auto-distribute shared DX11 texture-hash overrides (`this = Resource...`) onto every matched 3D mesh part
        // whose live-probed `KnownDx11TextureHashes` (or its shared-atlas equivalence group) uses that exact DX11 texture hash.
        if (allClassicTexByHash.Count > 0)
        {
            foreach (var (draw, part, _, vg) in bestMatches)
            {
                if (draw.IsNullIb || draw.IsSkipOnlyPreSkinProducer) continue;
                var groupParts = atlasGroupByPartId.TryGetValue(part.PartId, out var gp) ? gp : [part];
                var effectiveSlotHashes = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var member in groupParts)
                {
                    if (member.KnownDx11TextureHashes is not { Count: > 0 }) continue;
                    foreach (var (sKey, sHashes) in member.KnownDx11TextureHashes)
                    {
                        var sNorm = Dx11IniSyntax.ResolveTextureSlot(sKey, part.TextureSlotMap);
                        // Only pool primary atlas slots (ps-t3..ps-t6) across group peers; keep part-own slots as-is.
                        if (!ReferenceEquals(member, part) && sNorm is not ("ps-t3" or "ps-t4" or "ps-t5" or "ps-t6"))
                        {
                            continue;
                        }
                        if (!effectiveSlotHashes.TryGetValue(sNorm, out var hSet))
                        {
                            hSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            effectiveSlotHashes[sNorm] = hSet;
                        }
                        foreach (var sh in sHashes) hSet.Add(sh);
                    }
                }

                // Dual-skin shared-IB mods (e.g. Aria default robot + Dissonance robot sharing Form2Body IB `e5209571`)
                // often guard each skin's `this =` texture hash override behind a skin-detector flag (`$active4 == 0/1`).
                // Pool strictly-conditional overrides from sibling skins of the same character that share this exact Dx12IbHash.
                if (!string.IsNullOrWhiteSpace(part.Dx12IbHash))
                {
                    foreach (var otherSkin in bestProfile.Skins)
                    {
                        if (ReferenceEquals(otherSkin, bestSkin)) continue;
                        foreach (var otherPart in otherSkin.Parts)
                        {
                            if (!part.Dx12IbHash.Equals(otherPart.Dx12IbHash, StringComparison.OrdinalIgnoreCase)
                                || otherPart.KnownDx11TextureHashes is not { Count: > 0 })
                            {
                                continue;
                            }
                            foreach (var (sKey, sHashes) in otherPart.KnownDx11TextureHashes)
                            {
                                var sNorm = Dx11IniSyntax.ResolveTextureSlot(sKey, part.TextureSlotMap);
                                if (sNorm is not ("ps-t3" or "ps-t4" or "ps-t5" or "ps-t6")) continue;
                                foreach (var sh in sHashes)
                                {
                                    if (!allClassicTexByHash.TryGetValue(sh, out var sibBody)
                                        || !IsStrictlyConditionalThisOverride(sibBody))
                                    {
                                        continue;
                                    }
                                    if (!effectiveSlotHashes.TryGetValue(sNorm, out var hSet))
                                    {
                                        hSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                        effectiveSlotHashes[sNorm] = hSet;
                                    }
                                    hSet.Add(sh);
                                }
                            }
                        }
                    }
                }
                if (effectiveSlotHashes.Count == 0) continue;

                var alreadyBound = CollectAlreadyBoundSlots(draw, part, vg);

                var hashSlotSets = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var (sNorm, sHashes) in effectiveSlotHashes)
                {
                    foreach (var sh in sHashes)
                    {
                        if (!hashSlotSets.TryGetValue(sh, out var set))
                        {
                            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            hashSlotSets[sh] = set;
                        }
                        set.Add(sNorm);
                    }
                }

                foreach (var (normSlot, texHashes) in effectiveSlotHashes)
                {
                    if (alreadyBound.Contains(normSlot)) continue;
                    // Phase 2.4 safety net: only auto-distribute when a single unambiguous texture hash in this
                    // part's (or shared-atlas group's) KnownDx11TextureHashes is overridden by the mod (or when
                    // multiple matched hashes are 2048/1024 LOD aliases with identical override bodies, OR when
                    // every distinct matched body is strictly conditional and can be safely merged).
                    var hitHashes = texHashes
                        .Where(h => allClassicTexByHash.ContainsKey(h))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (hitHashes.Count == 0) continue;
                    string? mergedConditionalBody = null;
                    if (hitHashes.Count > 1 && DistinctNormalizedBodies(hitHashes, allClassicTexByHash).Count != 1)
                    {
                        var exclusiveHits = hitHashes
                            .Where(h => hashSlotSets.TryGetValue(h, out var slots) && slots.Count == 1)
                            .ToList();
                        if (exclusiveHits.Count > 0 && DistinctNormalizedBodies(exclusiveHits, allClassicTexByHash).Count == 1)
                        {
                            hitHashes = exclusiveHits;
                        }
                        else
                        {
                            var semanticHits = hitHashes
                                .Where(h => BodyMatchesSlotSemantics(normSlot, allClassicTexByHash[h]))
                                .ToList();
                            if (semanticHits.Count > 0 && DistinctNormalizedBodies(semanticHits, allClassicTexByHash).Count == 1)
                            {
                                hitHashes = semanticHits;
                            }
                            else if (hitHashes.All(h => IsStrictlyConditionalThisOverride(allClassicTexByHash[h])))
                            {
                                var seenNormBodies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                var distinctRawBodies = new List<string>();
                                foreach (var h in hitHashes)
                                {
                                    var normBody = NormalizeClassicTexBody(allClassicTexByHash[h]);
                                    if (seenNormBodies.Add(normBody))
                                    {
                                        distinctRawBodies.Add(allClassicTexByHash[h].Trim());
                                    }
                                }
                                if (distinctRawBodies.Count > 0)
                                {
                                    mergedConditionalBody = string.Join("\n", distinctRawBodies);
                                }
                                else
                                {
                                    continue;
                                }
                            }
                            else
                            {
                                continue;
                            }
                        }
                    }
                    var hitHash = hitHashes[0];
                    draw.SiblingTextures?.Add((normSlot, mergedConditionalBody ?? allClassicTexByHash[hitHash], hitHash));
                    alreadyBound.Add(normSlot);
                    attachedClassicXxmiCount++;
                }
            }
        }

        // DBMT / yyzj comment-tagged `this =` texture overrides: `; <ibHash>_<idx>_<texHash>_Hash_<SlotMap>.dds`
        // Directly bind onto matching IB draws even when the DX11 texture hash is not yet catalogued in profiles/*.json.
        if (allClassicTexByHash.Count > 0)
        {
            var dbmtByIbAndSlot = new Dictionary<(string IbHash, string Slot), (string Body, string Hash)>();
            foreach (var (texHash, body) in allClassicTexByHash)
            {
                var dm = Regex.Match(
                    body,
                    @";\s*([0-9a-fA-F]{8})_\d+_[0-9a-fA-F]{8}_Hash_(DiffuseMap|LightMap|MaterialMap|HighLightMap|NormalMap)\b",
                    RegexOptions.IgnoreCase);
                if (!dm.Success) continue;
                var ibHash = dm.Groups[1].Value.ToLowerInvariant();
                var slot = dm.Groups[2].Value.ToLowerInvariant() switch
                {
                    "diffusemap" => "ps-t3",
                    "normalmap" => "ps-t4",
                    "lightmap" => "ps-t5",
                    "materialmap" or "highlightmap" => "ps-t6",
                    _ => string.Empty
                };
                if (string.IsNullOrEmpty(slot)) continue;
                dbmtByIbAndSlot.TryAdd((ibHash, slot), (body, texHash));
            }

            if (dbmtByIbAndSlot.Count > 0)
            {
                foreach (var (draw, part, _, vg) in bestMatches)
                {
                    if (draw.IsNullIb || draw.IsSkipOnlyPreSkinProducer) continue;
                    var candidateIbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (!string.IsNullOrWhiteSpace(draw.Dx11Hash)) candidateIbs.Add(draw.Dx11Hash.Trim().ToLowerInvariant());
                    if (part.KnownDx11Hashes is not null)
                    {
                        foreach (var kh in part.KnownDx11Hashes)
                        {
                            if (!string.IsNullOrWhiteSpace(kh)) candidateIbs.Add(kh.Trim().ToLowerInvariant());
                        }
                    }
                    if (candidateIbs.Count == 0) continue;

                    var alreadyBound = CollectAlreadyBoundSlots(draw, part, vg);
                    foreach (var ibh in candidateIbs)
                    {
                        foreach (var slot in new[] { "ps-t3", "ps-t4", "ps-t5", "ps-t6" })
                        {
                            if (alreadyBound.Contains(slot)) continue;
                            if (dbmtByIbAndSlot.TryGetValue((ibh, slot), out var found))
                            {
                                draw.SiblingTextures?.Add((slot, found.Body, found.Hash));
                                alreadyBound.Add(slot);
                                attachedClassicXxmiCount++;
                            }
                        }
                    }
                }
            }
        }

        // Propagate classic `this =` SiblingTextures (e.g. legacy uncatalogued hashes attached via sequential
        // CommandListSkinTexture association on one part) to sibling parts in the same shared-atlas group
        // whenever all donors in the group agree on a single unambiguous override body for that slot.
        var processedAtlasGroups = new HashSet<List<CharacterPartProfile>>(ReferenceEqualityComparer.Instance);
        foreach (var groupParts in atlasGroupByPartId.Values)
        {
            if (groupParts.Count < 2 || !processedAtlasGroups.Add(groupParts)) continue;
            var groupPartIds = groupParts.Select(p => p.PartId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var groupDraws = bestMatches
                .Where(m => !m.Draw.IsNullIb && !m.Draw.IsSkipOnlyPreSkinProducer && groupPartIds.Contains(m.Part.PartId))
                .ToList();
            if (groupDraws.Count < 2) continue;

            foreach (var targetSlot in new[] { "ps-t3", "ps-t4", "ps-t5", "ps-t6" })
            {
                var donors = new List<(string Body, string Hash, string NormBody)>();
                foreach (var (d, p, _, _) in groupDraws)
                {
                    if (d.SiblingTextures is not { Count: > 0 }) continue;
                    foreach (var (sk, body, texHash) in d.SiblingTextures)
                    {
                        if (string.IsNullOrWhiteSpace(texHash)) continue;
                        var normSlot = Dx11IniSyntax.ResolveTextureSlot(sk, p.TextureSlotMap);
                        if (!normSlot.Equals(targetSlot, StringComparison.OrdinalIgnoreCase)) continue;
                        donors.Add((body, texHash, NormalizeClassicTexBody(body)));
                    }
                }

                if (donors.Count == 0) continue;
                var distinctNormBodies = donors.Select(x => x.NormBody).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (distinctNormBodies.Count != 1) continue;

                var chosen = donors[0];
                foreach (var (d, p, _, v) in groupDraws)
                {
                    var alreadyBound = CollectAlreadyBoundSlots(d, p, v);
                    if (alreadyBound.Contains(targetSlot)) continue;
                    d.SiblingTextures?.Add((targetSlot, chosen.Body, chosen.Hash));
                    attachedClassicXxmiCount++;
                }
            }
        }

        // Compute merged bone ceilings for valid multi-part skeleton assembly groups (only when ALL source parts
        // in a group matched to live game parts with BoneCount > 0).
        var mergedBoneCeilingByDx12IbHash = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (multiPartSkeletonGroupsByVbHash is { Count: > 0 })
        {
            foreach (var groupHashes in multiPartSkeletonGroupsByVbHash)
            {
                if (groupHashes.Count < 2) continue;
                var matchedGroupParts = new List<CharacterPartProfile>();
                var allMatched = true;
                foreach (var vh in groupHashes)
                {
                    var mp = bestMatches
                        .FirstOrDefault(m => m.VbGroup is not null
                                             && m.Part.PreSkin?.BoneCount > 0
                                             && m.VbGroup.Dx11Hash.Equals(vh, StringComparison.OrdinalIgnoreCase))
                        .Part;
                    if (mp is null)
                    {
                        allMatched = false;
                        break;
                    }
                    matchedGroupParts.Add(mp);
                }

                if (allMatched && matchedGroupParts.Count >= 2)
                {
                    var totalCeiling = matchedGroupParts
                        .GroupBy(p => p.Dx12IbHash, StringComparer.OrdinalIgnoreCase)
                        .Sum(g => g.First().PreSkin!.BoneCount!.Value);
                    foreach (var mp in matchedGroupParts)
                    {
                        if (!mergedBoneCeilingByDx12IbHash.TryGetValue(mp.Dx12IbHash, out var prev) || totalCeiling > prev)
                        {
                            mergedBoneCeilingByDx12IbHash[mp.Dx12IbHash] = totalCeiling;
                        }
                    }
                }
            }
        }

        // Pre-scan for parts with severe unrecoverable bone OOB (old-skeleton meshes where >=5% vertices are
        // purely OOB or >=10% are majority-OOB). When other healthy parts exist in the same mod, skip the broken
        // part so the character falls back to vanilla for that part instead of collapsing/stretching in DX12.
        var severeOobIbHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var severeOobDetails = new Dictionary<string, (string PartId, string SectionName, int MaxBone, int LiveBoneCount, int DomOob, int TotalVerts)>(StringComparer.OrdinalIgnoreCase);
        var preCheckedBoneParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (draw, part, _, vg) in bestMatches)
        {
            if (part.PreSkin?.BoneCount is not int liveBoneCount
                || liveBoneCount <= 0
                || draw.IsNullIb
                || string.IsNullOrEmpty(draw.IndexResource)
                || vg?.BlendResource is null)
            {
                continue;
            }
            if (!resourcesByKey.TryGetValue((vg.SourceIni, vg.BlendResource.ToLowerInvariant()), out var bKv)
                || !bKv.TryGetValue("filename", out var bRawFile)
                || !preCheckedBoneParts.Add(part.Dx12IbHash))
            {
                continue;
            }
            var bStride = bKv.TryGetValue("stride", out var bStr) && int.TryParse(bStr, out var bp) ? bp : part.PreSkin.BlendStride;
            if (bStride < 32) continue;

            var bVfs = vfs.ResolvePath(Dx11IniSyntax.GetPosixParent(vg.SourceIni), bRawFile);
            if (bVfs is null || !vfs.HasBytes(bVfs)) continue;

            var effectiveBoneLimit = mergedBoneCeilingByDx12IbHash.TryGetValue(part.Dx12IbHash, out var mergedLimit)
                ? Math.Max(liveBoneCount, mergedLimit)
                : liveBoneCount;

            var bBytes = vfs.ReadBytes(bVfs);
            var (maxB, _) = Dx11AssetUpgrader.InspectBlendBoneRange(bBytes, bStride);
            if (maxB < effectiveBoneLimit) continue;

            var (totalV, _, domOob, pureOob) = Dx11AssetUpgrader.InspectBlendOutOfBoundsStats(bBytes, bStride, effectiveBoneLimit);
            if (totalV > 0 && (pureOob >= Math.Max(16, (int)(totalV * 0.05)) || domOob >= Math.Max(32, (int)(totalV * 0.10))))
            {
                severeOobIbHashes.Add(part.Dx12IbHash);
                severeOobDetails[part.Dx12IbHash] = (part.PartId, draw.SectionName, maxB, effectiveBoneLimit, domOob, totalV);
            }
        }

        if (severeOobIbHashes.Count > 0 && bestMatches.Any(m => !severeOobIbHashes.Contains(m.Part.Dx12IbHash)))
        {
            bestMatches = bestMatches.Where(m => !severeOobIbHashes.Contains(m.Part.Dx12IbHash)).ToList();
            foreach (var info in severeOobDetails.Values)
            {
                warnings.Add($"【旧版骨架越界保护】部位 {info.PartId} ({info.SectionName}) 有 {info.DomOob}/{info.TotalVerts} 个顶点主权重超出当前游戏 {info.LiveBoneCount} 根骨骼上限（最大骨骼 {info.MaxBone}），已自动跳过该部位并保留原版模型以防拉丝/塌缩；其余部位正常转换。");
            }
        }

        var plans = new List<MatchedMeshPlan>();
        var checkedBoneParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (draw, part, range, vg) in bestMatches)
        {
            if (part.PreSkin is not null && !draw.IsNullIb && !string.IsNullOrEmpty(draw.IndexResource) && (vg is null || (vg.Variants.Count == 0 && (string.IsNullOrEmpty(vg.PositionResource) || string.IsNullOrEmpty(vg.BlendResource)))))
            {
                warnings.Add($"部位 {part.PartId} ({draw.SectionName}) 未关联到新的 Position/Blend 顶点流，将按静态/跳过方式处理。");
            }

            var blendStride = part.PreSkin?.BlendStride ?? 32;
            Dictionary<string, string>? blendKv = null;
            if (vg?.BlendResource is not null
                && resourcesByKey.TryGetValue((vg.SourceIni, vg.BlendResource.ToLowerInvariant()), out blendKv)
                && blendKv.TryGetValue("stride", out var strideStr)
                && int.TryParse(strideStr, out var parsedStride))
            {
                blendStride = parsedStride;
            }

            // Early/outdated DX11 mod skeleton compatibility check (compares Blend.buf bone indices against live game BoneCount).
            if (part.PreSkin?.BoneCount is int liveBoneCount
                && liveBoneCount > 0
                && !draw.IsNullIb
                && !string.IsNullOrEmpty(draw.IndexResource)
                && vg?.BlendResource is not null
                && blendKv is not null
                && blendKv.TryGetValue("filename", out var blendRawFile)
                && checkedBoneParts.Add(part.Dx12IbHash))
            {
                var blendVfs = vfs.ResolvePath(Dx11IniSyntax.GetPosixParent(vg.SourceIni), blendRawFile);
                if (blendVfs is not null && vfs.HasBytes(blendVfs))
                {
                    var effectiveBoneLimit = mergedBoneCeilingByDx12IbHash.TryGetValue(part.Dx12IbHash, out var mergedLimit)
                        ? Math.Max(liveBoneCount, mergedLimit)
                        : liveBoneCount;
                    var isMergedCeiling = effectiveBoneLimit > liveBoneCount;

                    var blendBytes = vfs.ReadBytes(blendVfs);
                    var (maxBone, distinctBones) = Dx11AssetUpgrader.InspectBlendBoneRange(blendBytes, blendStride);
                    if (maxBone >= effectiveBoneLimit)
                    {
                        var (totalV, anyOob, domOob, pureOob) = Dx11AssetUpgrader.InspectBlendOutOfBoundsStats(blendBytes, blendStride, effectiveBoneLimit);
                        if (blendStride == 32 && totalV > 0 && pureOob == 0 && domOob < Math.Max(32, (int)(totalV * 0.10)))
                        {
                            warnings.Add($"【越界脏权重已自动清理】部位 {part.PartId} ({draw.SectionName}) 检测到 {anyOob}/{totalV} 个顶点附带越界骨骼权重（最大 {maxBone} >= 当前游戏 {effectiveBoneLimit} 根），但有效骨骼权重完整，转换时已自动清零越界槽位。");
                        }
                        else
                        {
                            warnings.Add($"【早期/旧版 Mod 骨骼预警】部位 {part.PartId} ({draw.SectionName}) 含有越界骨骼索引（最大 {maxBone} >= 当前游戏 {effectiveBoneLimit} 根），进游戏极易爆模；建议寻找适配当前版本的修复版 Mod。");
                        }
                    }
                    else if (!isMergedCeiling
                        && liveBoneCount >= 16
                        && maxBone >= 8
                        && distinctBones >= (int)Math.Ceiling((maxBone + 1) * 0.90)
                        && (maxBone + 1) <= (int)(liveBoneCount * 0.75))
                    {
                        warnings.Add($"【早期/旧版 Mod 骨骼预警】部位 {part.PartId} ({draw.SectionName}) 仅连续覆盖 0..{maxBone} 共 {maxBone + 1} 根骨骼，而当前游戏该部位为 {liveBoneCount} 根骨骼，疑似早期版本 Mod（游戏更新后骨骼表已变化），进游戏可能爆模或错位；建议寻找评论区修复版，或在 port_v2.ini 中移除该部位替换以保留原版模型。");
                    }
                }
            }

            plans.Add(new MatchedMeshPlan(
                draw.SourceIni,
                draw.SectionName,
                draw.Dx11Hash,
                part.PartId,
                range.SubpartName,
                part.Dx12IbHash,
                range.FirstIndex,
                range.IndexCount,
                HasPreSkin: part.PreSkin is not null && vg is not null && !string.IsNullOrEmpty(vg.PositionResource) && !string.IsNullOrEmpty(vg.BlendResource),
                BlendStride: blendStride,
                PositionResource: vg?.PositionResource,
                BlendResource: vg?.BlendResource,
                TexcoordResource: vg?.TexcoordResource ?? draw.InlineVb1Texcoord,
                IndexResource: draw.IndexResource));
        }

        // Early/legacy XXMI texture-hash warning: old mods using `this =` without `Resource\ZZMI\*` often omit
        // explicit Diffuse overrides on secondary meshes that previously piggybacked on a shared DX11 texture hash.
        if (attachedClassicXxmiCount > 0 && !hasAnyZzmiTextureSlot)
        {
            var partsWithDiffuse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var partsMissingDiffuse = new List<string>();
            var seenParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (draw, part, _, vg) in bestMatches)
            {
                if (draw.IsNullIb || part.PreSkin is null || string.IsNullOrEmpty(draw.IndexResource)) continue;
                var boundSlots = Dx11IniSyntax.CollectBoundPsSlots(draw.Body, part.TextureSlotMap);
                var hasDiffuse = boundSlots.Contains("ps-t3")
                    || (draw.SiblingTextures?.Any(t => Dx11IniSyntax.ResolveTextureSlot(t.SlotKind, part.TextureSlotMap).Equals("ps-t3", StringComparison.OrdinalIgnoreCase)) == true)
                    || (vg?.ExtraTextureBindings?.Any(t => t.Slot == 3) == true);
                if (hasDiffuse)
                {
                    partsWithDiffuse.Add(part.PartId);
                }
                else if (seenParts.Add(part.PartId))
                {
                    partsMissingDiffuse.Add(part.PartId);
                }
            }

            partsMissingDiffuse.RemoveAll(partsWithDiffuse.Contains);
            if (partsWithDiffuse.Count > 0 && partsMissingDiffuse.Count > 0)
            {
                warnings.Add($"【早期/旧版 Mod 贴图预警】该 Mod 使用早期 XXMI 贴图哈希写法（this =，未声明 Resource\\ZZMI\\*），部位 {string.Join(", ", partsMissingDiffuse)} 未单独绑定主贴图（旧版 DX11 常依赖与其他部位共享贴图哈希生效）；若进游戏出现发黑或混入原版衣服贴图，建议先使用评论区修复版 INI。");
            }
        }

        // Warn when a 3D mesh mod has unmatched pure-texture overrides and a primary part (Body/Hair) lacks `ps-t3` (Diffuse),
        // which strongly indicates missing legacy DX11 texture hashes in the character profile (would render vanilla texture on modded UV).
        var unmatchedPureTexCount = pureTexOverrides.Count(p => !p.IsSkipOnly && !p.IsFlagOnly)
            - bestPureTex.Where(p => !p.Override.IsSkipOnly && !p.Override.IsFlagOnly).Select(p => p.Override).Distinct().Count();
        if (unmatchedPureTexCount > 0 && bestMatches.Count > 0)
        {
            var pureTexPartsWithDiffuse = bestPureTex
                .Where(p => !p.Override.IsSkipOnly
                            && !p.Override.IsFlagOnly
                            && (string.Equals(p.TargetSlot, "ps-t3", StringComparison.OrdinalIgnoreCase)
                                || Dx11IniSyntax.CollectBoundPsSlots(p.Override.Body, p.Part.TextureSlotMap).Contains("ps-t3")))
                .Select(p => p.Part.PartId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var primaryMissingDiffuse = bestMatches
                .Where(m => !m.Draw.IsNullIb
                            && m.Part.PreSkin is not null
                            && !string.IsNullOrEmpty(m.Draw.IndexResource)
                            && (m.Part.PartId.Equals("Body", StringComparison.OrdinalIgnoreCase)
                                || m.Part.PartId.Equals("Hair", StringComparison.OrdinalIgnoreCase)))
                .GroupBy(m => m.Part.PartId, StringComparer.OrdinalIgnoreCase)
                .Where(g => !pureTexPartsWithDiffuse.Contains(g.Key)
                            && !g.Any(m =>
                                Dx11IniSyntax.CollectBoundPsSlots(m.Draw.Body, m.Part.TextureSlotMap).Contains("ps-t3")
                                || (m.Draw.SiblingTextures?.Any(t => Dx11IniSyntax.ResolveTextureSlot(t.SlotKind, m.Part.TextureSlotMap).Equals("ps-t3", StringComparison.OrdinalIgnoreCase)) == true)
                                || (m.VbGroup?.ExtraTextureBindings?.Any(t => t.Slot == 3) == true)))
                .Select(g => g.Key)
                .ToList();

            if (primaryMissingDiffuse.Count > 0)
            {
                warnings.Add($"【疑似缺少历史贴图哈希】主部位 {string.Join(", ", primaryMissingDiffuse)} 已替换 3D 模型但未绑定 ps-t3（主贴图），且源 Mod 仍有 {unmatchedPureTexCount} 个未命中的纯贴图段；若进游戏显示原版贴图，请补充该角色指纹的旧版 DX11 贴图哈希。");
            }
        }

        foreach (var extWarning in ExternalLibraryAdapter.CollectPreflightWarnings(docs))
        {
            warnings.Add(extWarning);
        }

        var matchedIbResourceKeys = bestMatches
            .Where(m => !m.Draw.IsNullIb && !string.IsNullOrEmpty(m.Draw.IndexResource))
            .Select(m => (m.Draw.SourceIni.ToLowerInvariant(), m.Draw.IndexResource!.ToLowerInvariant()))
            .ToHashSet();
        var unmatchedDraws = ibDraws
            .Where(d => !bestMatches.Any(m => ReferenceEquals(m.Draw, d)
                                              || (m.Draw.SourceIni.Equals(d.SourceIni, StringComparison.OrdinalIgnoreCase)
                                                  && m.Draw.SectionName.Equals(d.SectionName, StringComparison.OrdinalIgnoreCase))))
            .ToList();
        var unmatchedPureSkipDraws = unmatchedDraws
            .Where(IsPureConditionalOrDirectSkipIbOverride)
            .ToList();
        var realUnmatchedDraws = unmatchedDraws
            .Except(unmatchedPureSkipDraws)
            .Where(d => !(Regex.IsMatch(d.SectionName, @"[._]1024$", RegexOptions.IgnoreCase)
                          && !string.IsNullOrEmpty(d.IndexResource)
                          && matchedIbResourceKeys.Contains((d.SourceIni.ToLowerInvariant(), d.IndexResource.ToLowerInvariant()))))
            .ToList();

        var unmatchedCount = realUnmatchedDraws.Count;
        if (unmatchedCount > 0)
        {
            var unmatchedNames = realUnmatchedDraws
                .Select(d => $"{d.SectionName}({d.Dx11Hash})")
                .Take(6);
            warnings.Add($"有 {unmatchedCount} 个附加网格未在当前皮肤指纹中登记，转换时将跳过：{string.Join(", ", unmatchedNames)}（如该部位已抓帧为 Part3/Part4，可在「抓帧建档」用「隐藏看部位」确认并改名为对应部位名如 Tail/Wings 后覆盖入库）");
        }

        var matchedSkipHashes = bestPureTex
            .Where(p => p.Override.IsSkipOnly)
            .Select(p => p.Override.Dx11Hash)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unmatchedSkipOverrides = pureTexOverrides
            .Where(p => p.IsSkipOnly && !matchedSkipHashes.Contains(p.Dx11Hash))
            .Select(p => $"{p.SectionName}({p.Dx11Hash})")
            .Concat(unmatchedPureSkipDraws.Select(d => $"{d.SectionName}({d.Dx11Hash})"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unmatchedSkipOverrides.Count > 0)
        {
            var unmatchedSkipLabels = unmatchedSkipOverrides.Take(6);
            warnings.Add($"有 {unmatchedSkipOverrides.Count} 个原版部件隐藏段（handling = skip）未在当前皮肤指纹中命中，转换时已略过：{string.Join(", ", unmatchedSkipLabels)}（若进游戏有原版衣饰重叠，请在对应角色站场时用 skin-probe 补齐缺失部位指纹）");
        }

        // Warn when two distinct DX11 IB hashes collapse onto the exact same DX12 (PartId, SubpartName) range.
        foreach (var grp in bestMatches
                     .Where(m => !m.Draw.IsNullIb)
                     .GroupBy(m => (PartId: m.Part.PartId, Subpart: m.Range.SubpartName)))
        {
            var distinctHashes = grp
                .Select(m => m.Draw.Dx11Hash)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (distinctHashes.Count > 1)
            {
                warnings.Add($"【同部位双哈希碰撞】多个不同 DX11 IB 哈希（{string.Join(", ", distinctHashes)}）同时映射到 {grp.Key.PartId}/{grp.Key.Subpart}，如游戏内出现部件重叠或缺失，请核查指纹库是否需要拆分独立部位。");
            }
        }

        if (docs.Any(d => Dx11IniSyntax.TtlUsageRegex.IsMatch(d.RawText)))
        {
            warnings.Add("[TTLib 半透明管线] 检测到此 Mod 使用了 ZZMI TTLib 透明材质库（丝袜/薄纱/半透明效果）；DX12 转换器已自动映射为原生 RT0 动态半透明混合管线（CommandList\\PB\\TTLDraw，支持全局与快捷键动态透明度）。");
        }

        var skinMatch = new SkinMatchResult(
            bestProfile.Id,
            bestProfile.DisplayName,
            bestSkin.SkinId,
            bestSkin.DisplayName,
            bestSkin.GameVersion,
            bestMatches.Select(m => m.Part.PartId)
                .Concat(bestPureTex.Select(p => p.Part.PartId))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            bestScore,
            IsExactSkinMatch: true);

        var readiness = blockers.Count > 0
            ? AutoConvertReadiness.NeedsManualOrAi
            : (warnings.Count > 0 ? AutoConvertReadiness.ReadyWithWarnings : AutoConvertReadiness.Ready);

        var report = new AutoConvertPreflightReport(
            readiness,
            sourcePath,
            skinMatch,
            bestMatches.Count,
            unmatchedCount,
            bestPureTex.Count,
            frontend.HasCustomHlsl,
            blockers,
            warnings,
            plans);

        return new Dx11MatchedModIr(
            report,
            docs,
            bestProfile,
            bestSkin,
            bestMatches,
            bestPureTex,
            frontend.ActiveFlagsToInject,
            frontend.ShapeKeyPipelines,
            frontend.StrippedSectionNames,
            frontend.LiveMorphPipelines,
            frontend.TextureComputeShaders,
            frontend.IbWrapperHasDrawAutoHashes,
            frontend.IbWrapperHasUnconditionalSkipHashes,
            additionalTargets.Count > 0 ? additionalTargets : null,
            primarySkinDx12Ibs);
    }

    private static bool IsPureConditionalOrDirectSkipIbOverride(IbDrawInfo d) =>
        !d.IsNullIb
        && string.IsNullOrEmpty(d.IndexResource)
        && !Regex.IsMatch(d.Body, @"^[ \t]*(?:ib[ \t]*=|drawindexed\b)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
        && !Dx11IniSyntax.ContainsTextureBinding(d.Body)
        && Regex.IsMatch(d.Body, @"^[ \t]*handling[ \t]*=[ \t]*skip\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    private static readonly Regex VbLikeSectionNameRegex = new(
        @"(?:^|[^a-z0-9])vb\d*(?:$|[^a-z0-9])|(?:position|blend|texcoord|drawvb|vertexlimit)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VbSlotBindingRegex = new(
        @"^[ \t]*vb[012][ \t]*=",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<LearnedPartDx11Mapping> CollectLearnedMappings(Dx11MatchedModIr analysis)
    {
        var list = new List<LearnedPartDx11Mapping>();
        var primaryIbs = analysis.PrimarySkinDx12IbHashes;
        foreach (var (draw, part, _, vg) in analysis.MatchedDraws)
        {
            if (primaryIbs is not null && !primaryIbs.Contains(part.Dx12IbHash))
            {
                continue;
            }
            var vbHashes = new List<string>();
            if (vg is not null)
            {
                if (!string.IsNullOrWhiteSpace(vg.Dx11Hash)) vbHashes.Add(vg.Dx11Hash);
                if (!string.IsNullOrWhiteSpace(vg.TexcoordDx11Hash)) vbHashes.Add(vg.TexcoordDx11Hash);
                if (!string.IsNullOrWhiteSpace(vg.VlrDx11Hash)) vbHashes.Add(vg.VlrDx11Hash);
            }

            Dictionary<string, List<string>>? texHashes = null;
            if (draw.SiblingTextures is { Count: > 0 })
            {
                foreach (var (slotKind, _, dx11TexHash) in draw.SiblingTextures)
                {
                    if (string.IsNullOrWhiteSpace(dx11TexHash)) continue;
                    var slot = Dx11IniSyntax.ResolveTextureSlot(slotKind, part.TextureSlotMap);
                    texHashes ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    if (!texHashes.TryGetValue(slot, out var slotList))
                    {
                        slotList = [];
                        texHashes[slot] = slotList;
                    }
                    if (!slotList.Contains(dx11TexHash, StringComparer.OrdinalIgnoreCase))
                    {
                        slotList.Add(dx11TexHash);
                    }
                }
            }

            // Guard: never pollute KnownDx11Hashes with IsNullIb sections, VB-like sections, or hashes already classified as VB hashes.
            var isKnownVbHash = vbHashes.Contains(draw.Dx11Hash, StringComparer.OrdinalIgnoreCase)
                || (part.KnownDx11VbHashes?.Contains(draw.Dx11Hash, StringComparer.OrdinalIgnoreCase) == true);
            var isSuspiciousVbSection = VbLikeSectionNameRegex.IsMatch(draw.SectionName)
                || (string.IsNullOrEmpty(draw.IndexResource) && VbSlotBindingRegex.IsMatch(draw.Body));
            var canLearnIbHash = !draw.IsNullIb
                && !string.IsNullOrWhiteSpace(draw.Dx11Hash)
                && !isKnownVbHash
                && !isSuspiciousVbSection;

            List<string> ibHashes = canLearnIbHash ? [draw.Dx11Hash] : [];
            if (ibHashes.Count > 0 || vbHashes.Count > 0 || texHashes is { Count: > 0 })
            {
                list.Add(new LearnedPartDx11Mapping(part.Dx12IbHash, ibHashes, vbHashes, texHashes, PartId: part.PartId));
            }
        }

        foreach (var (pt, part, matchedSlot) in analysis.MatchedPureTextures)
        {
            if (primaryIbs is not null && !primaryIbs.Contains(part.Dx12IbHash))
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(pt.Dx11Hash)) continue;
            if (VbLikeSectionNameRegex.IsMatch(pt.SectionName)
                || (part.KnownDx11VbHashes?.Contains(pt.Dx11Hash, StringComparer.OrdinalIgnoreCase) == true))
            {
                continue;
            }

            // Guard: never auto-learn unverified 0-hash semantic fallback pure-texture overrides into KnownDx11Hashes / KnownDx11TextureHashes.
            var isVerifiedExactHash = (part.KnownDx11Hashes?.Contains(pt.Dx11Hash, StringComparer.OrdinalIgnoreCase) == true)
                || (part.KnownDx11TextureHashes?.Values.Any(hs => hs.Contains(pt.Dx11Hash, StringComparer.OrdinalIgnoreCase)) == true);
            if (!isVerifiedExactHash)
            {
                continue;
            }

            if (pt.IsSkipOnly || pt.IsFlagOnly || !Regex.IsMatch(pt.Body, @"^[ \t]*this[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                list.Add(new LearnedPartDx11Mapping(part.Dx12IbHash, [pt.Dx11Hash], PartId: part.PartId));
            }
            else if (!string.IsNullOrWhiteSpace(matchedSlot))
            {
                list.Add(new LearnedPartDx11Mapping(
                    part.Dx12IbHash,
                    [],
                    Dx11TextureHashes: new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        [matchedSlot] = [pt.Dx11Hash]
                    },
                    PartId: part.PartId));
            }
        }

        return list;
    }

    public static HashSet<string> DetectCharacterHints(
        string sourcePath,
        List<ParsedIniDoc> docs,
        List<IbDrawInfo> ibDraws,
        IReadOnlyList<CharacterProfile> candidates,
        string? characterOverride)
    {
        var hints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(characterOverride))
        {
            var resolved = ZzzCharacterRegistry.Resolve(characterOverride);
            if (resolved is not null) hints.Add(resolved.Id);
            hints.Add(CharacterProfileService.NormalizeId(characterOverride));
            return hints;
        }

        // Tier A: Authoritative internal INI corpus (INI relative paths + TextureOverride IB section names).
        // Never let a cosplay/outfit title in the outer archive name (e.g. "Vivian wears Lindverne's Skin")
        // override a known character explicitly named inside the mod's own INI (e.g. Vivian.ini / TextureOverrideVivianBodyA).
        var iniCorpusSb = new StringBuilder();
        foreach (var d in docs)
        {
            iniCorpusSb.Append(' ').Append(d.RelativePosixPath);
        }
        foreach (var draw in ibDraws)
        {
            iniCorpusSb.Append(' ').Append(draw.SectionName);
        }
        var compactIniCorpus = Regex.Replace(iniCorpusSb.ToString().ToLowerInvariant(), @"[\s·・•\-_'\""\.\\/]+", string.Empty);

        static bool MatchesAnyToken(string compactCorpus, IEnumerable<string?> rawTokens)
        {
            foreach (var tok in rawTokens)
            {
                if (string.IsNullOrWhiteSpace(tok)) continue;
                var compactTok = Regex.Replace(tok.Trim().ToLowerInvariant(), @"[\s·・•\-_'\""\.\\/]+", string.Empty);
                // Avoid short 1-2 char ASCII false positives like "yi", "an", etc.
                var hasCjk = compactTok.Any(c => c >= 0x4E00 && c <= 0x9FFF);
                if (!hasCjk && compactTok.Length < 4) continue;
                if (hasCjk && compactTok.Length < 2) continue;

                if (compactCorpus.Contains(compactTok, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        // Check if the internal INI explicitly names ANY known ZZZ agent (even one not yet captured in candidateProfiles, e.g. Vivian Banshee).
        var iniRecognizedAnyKnownAgent = false;
        foreach (var reg in ZzzCharacterRegistry.GetAllCharacters())
        {
            var regTokens = new List<string?> { reg.Id, reg.NameZh, reg.NameEn };
            regTokens.AddRange(reg.Aliases);
            if (MatchesAnyToken(compactIniCorpus, regTokens))
            {
                iniRecognizedAnyKnownAgent = true;
                break;
            }
        }

        foreach (var prof in candidates)
        {
            var tokens = new List<string?> { prof.Id, prof.DisplayName, prof.DisplayNameEn };
            if (prof.Aliases is not null) tokens.AddRange(prof.Aliases);
            if (MatchesAnyToken(compactIniCorpus, tokens))
            {
                hints.Add(prof.Id);
            }
        }

        if (hints.Count > 0 || iniRecognizedAnyKnownAgent)
        {
            return hints;
        }

        // Tier B: Fallback to outer archive/folder path only when internal INI contains no recognizable character name (e.g. obfuscated mod.ini).
        var compactSourcePath = Regex.Replace(sourcePath.ToLowerInvariant(), @"[\s·・•\-_'\""\.\\/]+", string.Empty);
        foreach (var prof in candidates)
        {
            var tokens = new List<string?> { prof.Id, prof.DisplayName, prof.DisplayNameEn };
            if (prof.Aliases is not null) tokens.AddRange(prof.Aliases);
            if (MatchesAnyToken(compactSourcePath, tokens))
            {
                hints.Add(prof.Id);
            }
        }

        return hints;
    }

    public static (string CanonicalPart, int SubpartIndex)? ExtractSemanticPartFromSection(string sectionName)
    {
        var cleaned = Regex.Replace(sectionName, @"^TextureOverride[_\-\.]*", string.Empty, RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"(?:[_\-\.]+(?:IB|Draw|Blend|Position|Texcoord|VertexLimitRaise|Diffuse|NormalMap|LightMap|MaterialMap)(?:[_\-\.]+([A-D]))?|(?:IB|Draw|Blend|Position|Texcoord|VertexLimitRaise|Diffuse|NormalMap|LightMap|MaterialMap))$", "$1", RegexOptions.IgnoreCase);
        cleaned = cleaned.TrimEnd('_', '-', '.');

        var subpartIdx = 0;
        var subM = Regex.Match(cleaned, @"[_\-\.]*([A-D])$");
        if (subM.Success && subM.Index >= 3)
        {
            var before = cleaned[..subM.Index].TrimEnd('_', '-', '.');
            // Only treat trailing A-D (including _A/-A/.A) as subpart letter if preceded by a known part word (also handles WeaponAA -> WeaponA + subpart A).
            if (Regex.IsMatch(before, @"(?:Body|Hair|Head|Face|Legs?|Wings?|Tail|Cloak|Cape|Horns?|Weapon[A-D]?|Umbrella|Jacket|Coat|Dress|Skirt|EyeBrows?|Hat|Shoes?|Accessory|Tanuki|Kama|Lans|Backpack|Bag)\d*$", RegexOptions.IgnoreCase))
            {
                subpartIdx = subM.Groups[1].Value[0] - 'A';
                cleaned = before;
            }
        }

        var patterns = new (string Pattern, string Canonical)[]
        {
            (@"(?:FaceShadow|HairShadow|BangsShadow)\d*$", "FaceShadow"),
            (@"(?:EyeBrows?|Brows?)\d*$", "EyeBrows"),
            (@"(?:Face|Head)\d*$", "Face"),
            (@"(?:Hair)\d*$", "Hair"),
            (@"(?:Body)\d*$", "Body"),
            (@"(?:Legs?|Lower)\d*$", "Legs"),
            (@"(?:Wings?)\d*$", "Wings"),
            (@"(?:Tail)\d*$", "Tail"),
            (@"(?:Cloak|Cape)\d*$", "Cloak"),
            (@"(?:Horns?)\d*$", "Horns"),
            (@"(?:Weapon|Umbrella|Sword|Staff|Gun|Wheel)[A-D]?\d*$", "Weapon"),
            (@"(?:Accessory|Tanuki|Kama|Lans|Pet|Mascot|Backpack|Bag)\d*$", "Accessory"),
            (@"(?:Jacket|Coat)\d*$", "Jacket"),
            (@"(?:Dress)\d*$", "Dress"),
            (@"(?:Skirt)\d*$", "Skirt"),
            (@"(?:Hat)\d*$", "Hat")
        };

        foreach (var (pat, canon) in patterns)
        {
            if (Regex.IsMatch(cleaned, pat, RegexOptions.IgnoreCase))
            {
                return (canon, subpartIdx);
            }
        }
        return null;
    }

    public static HashSet<string> GetEffectiveDx11VbHashes(CharacterPartProfile part)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (part.KnownDx11VbHashes is not null)
        {
            foreach (var h in part.KnownDx11VbHashes)
            {
                if (!string.IsNullOrWhiteSpace(h)) set.Add(h.Trim());
            }
        }
        if (part.PreSkin?.OriginalVertexCount is int ov && ov > 0)
        {
            foreach (var vlr in Dx11HashCalculator.ComputeVertexLimitRaiseHashes(ov, 40))
            {
                set.Add(vlr);
            }
        }
        return set;
    }

    public static (CharacterPartProfile Part, PartDrawRange Range, int Score)? MatchDrawToSkin(
        IbDrawInfo draw,
        CharacterSkinProfile skin,
        bool isCharacterHinted = false,
        HashSet<int>? siblingFirstIndices = null,
        HashSet<string>? candidateVbHashes = null)
    {
        (CharacterPartProfile Part, PartDrawRange Range, int Score)? best = null;
        var semantic = isCharacterHinted ? ExtractSemanticPartFromSection(draw.SectionName) : null;
        var nonZeroSiblings = siblingFirstIndices is null
            ? []
            : siblingFirstIndices.Where(fi => fi > 0).ToList();

        foreach (var part in skin.Parts)
        {
            var hashHit = part.KnownDx11Hashes is not null
                && part.KnownDx11Hashes.Any(h => h.Equals(draw.Dx11Hash, StringComparison.OrdinalIgnoreCase));
            var effectiveVbs = GetEffectiveDx11VbHashes(part);
            var vbHashHit = (candidateVbHashes is { Count: > 0 } && effectiveVbs.Overlaps(candidateVbHashes))
                || effectiveVbs.Contains(draw.Dx11Hash);
            var anyExactHashHit = hashHit || vbHashHit;

            var allNonZeroSiblingsMatch = nonZeroSiblings.Count > 0
                && nonZeroSiblings.All(fi => part.Ranges.Any(r => r.FirstIndex == fi));
            var hasNonZeroSiblingConflict = nonZeroSiblings.Count > 0 && !allNonZeroSiblingsMatch;

            // Never allow a multi-subpart DX11 IB (e.g. {0, 17364}) to fuzzy-match a profile part missing those subparts,
            // and never allow pure 0-hash semantic fallback onto a part that ALREADY knows its exact DX11 IB/VB hashes
            // (prevents cross-character cosplay mods or different official skins from falsely matching and polluting profiles).
            var partHasKnownDx11Hashes = (part.KnownDx11Hashes is { Count: > 0 })
                || (part.KnownDx11VbHashes is { Count: > 0 });
            var semanticPartHit = semantic is not null
                && !draw.IndexCount.HasValue
                && !hasNonZeroSiblingConflict
                && !partHasKnownDx11Hashes
                && part.PartId.Equals(semantic.Value.CanonicalPart, StringComparison.OrdinalIgnoreCase);

            for (var rIdx = 0; rIdx < part.Ranges.Count; rIdx++)
            {
                var rng = part.Ranges[rIdx];
                var rangeHit = draw.IndexCount.HasValue
                    && rng.FirstIndex == draw.FirstIndex
                    && rng.IndexCount == draw.IndexCount.Value;
                var firstOnlyHit = !draw.IndexCount.HasValue && anyExactHashHit && rng.FirstIndex == draw.FirstIndex;
                var semanticRangeHit = semanticPartHit
                    && (rng.FirstIndex == draw.FirstIndex || (draw.FirstIndex == 0 && rIdx == semantic!.Value.SubpartIndex));
                // Legacy DX11 mods (e.g. ZZZ 1.x JaneHairB with match_first_index = 33780 vs 3.x HairB = 16986)
                // can hit the exact IB/VB hash while their historical match_first_index no longer matches any
                // current-version range. Use the section's subpart letter (A=0, B=1, ...) to disambiguate instead
                // of colliding onto ranges[0].
                var legacySubpartHit = anyExactHashHit
                    && !draw.IndexCount.HasValue
                    && !firstOnlyHit
                    && semantic is not null
                    && rIdx == semantic.Value.SubpartIndex;
                // Geometric proof: when a character is hinted and the DX11 IB declares non-zero subpart first_index
                // values that ALL match this profile part's ranges, match it even if auto-labeled Part3/Part4!
                var geometricSiblingHit = isCharacterHinted
                    && allNonZeroSiblingsMatch
                    && rng.FirstIndex == draw.FirstIndex;

                var score = (hashHit ? 10 : 0)
                    + (vbHashHit ? 10 : 0)
                    + (rangeHit ? 6 : 0)
                    + (firstOnlyHit ? 3 : 0)
                    + (legacySubpartHit ? 2 : 0)
                    + (geometricSiblingHit ? 12 : 0)
                    + (semanticRangeHit ? 4 : 0);
                if (score <= 0) continue;
                // Require exact range match, explicit known DX11 IB/VB/VLR hash match, geometric sibling match, or character-hinted semantic part match.
                if (!anyExactHashHit && !rangeHit && !geometricSiblingHit && !semanticRangeHit) continue;
                if (anyExactHashHit && !draw.IndexCount.HasValue && !firstOnlyHit && part.Ranges.Any(r => r.FirstIndex == draw.FirstIndex))
                {
                    continue;
                }
                if (anyExactHashHit && draw.IndexCount.HasValue && !rangeHit && part.Ranges.Any(r => r.FirstIndex == draw.FirstIndex && r.IndexCount == draw.IndexCount.Value))
                {
                    continue;
                }

                if (best is null || score > best.Value.Score)
                {
                    best = (part, rng, score);
                }
            }
        }
        return best;
    }


    /// <summary>
    /// Redirects IB draw sections that unconditionally borrow another part's stream-out VB (`vb0 = ResourceX`
    /// where `ResourceX = copy/ref so0` was produced by a VB-only group whose target part has no IB draw of its own,
    /// e.g. Miyabi Apostles drawing MiyabiBody via `ResourceBodyVB = copy so0` inside `TextureOverrideMiyabiLegsA2`)
    /// directly onto the producer part's DX12 IB + PreSkin. This avoids duplicate-IB draw collisions on the consumer
    /// part and ensures the producer part's PreSkin runs and skips the vanilla producer mesh cleanly.
    /// </summary>
    internal static void RedirectPureSo0BorrowedDrawsToProducerPart(
        List<(IbDrawInfo Draw, CharacterPartProfile Part, PartDrawRange Range, VbGroupInfo? VbGroup)> curMatches,
        List<VbGroupInfo> vbGroups,
        Dictionary<string, (string Ini, string Res, string Body)> texcoordByHash,
        CharacterSkinProfile skin)
    {
        if (curMatches.Count == 0 || vbGroups.Count == 0) return;

        var so0ProducerByAlias = new Dictionary<string, VbGroupInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var vg in vbGroups)
        {
            if (vg.So0AliasResources is not { Count: > 0 }) continue;
            foreach (var alias in vg.So0AliasResources)
            {
                so0ProducerByAlias.TryAdd(alias, vg);
            }
        }
        // Also collect `ResourceX = copy|ref vb0|so0` aliases captured inside IB draw sections
        // (including drawless/commented-out `IsNullIb` producers such as `[TextureOverrideMiyabiBodyA]`
        // that only copy their skinned `vb0` for another part's draw pass to consume).
        foreach (var (mDraw, mPart, _, mVg) in curMatches)
        {
            if (mPart.PreSkin is null || string.IsNullOrWhiteSpace(mDraw.Body)) continue;
            var resolvedVg = mVg ?? ResolveVbGroup(mDraw, mPart, vbGroups, texcoordByHash, skin);
            if (resolvedVg is null) continue;
            foreach (Match m in Regex.Matches(
                mDraw.Body,
                @"(?m)^\s*(Resource[^\s=]+)\s*=\s*(?:copy|ref)\s+(?:vb0|so0)\b",
                RegexOptions.IgnoreCase))
            {
                var alias = m.Groups[1].Value.Trim();
                so0ProducerByAlias.TryAdd(alias, resolvedVg);
            }
        }
        if (so0ProducerByAlias.Count == 0) return;

        static bool IsTextureHelperCommandList(string cmdName) =>
            cmdName.Equals("CommandListSkinTexture", StringComparison.OrdinalIgnoreCase)
            || cmdName.Contains("SlotFix", StringComparison.OrdinalIgnoreCase)
            || cmdName.Contains("TexFx", StringComparison.OrdinalIgnoreCase)
            || cmdName.Contains(@"\ZZMI\", StringComparison.OrdinalIgnoreCase)
            || cmdName.Contains(@"\PB\", StringComparison.OrdinalIgnoreCase)
            || cmdName.Contains(@"\RabbitFX\", StringComparison.OrdinalIgnoreCase);

        static bool HasOwnMeshDraw(IbDrawInfo d)
        {
            if (d.IsNullIb || d.IsSkipOnlyPreSkinProducer || string.IsNullOrWhiteSpace(d.Body))
                return false;
            if (Regex.IsMatch(d.Body, @"(?m)^\s*drawindexed\b", RegexOptions.IgnoreCase))
                return true;
            foreach (Match rm in Regex.Matches(d.Body, @"(?m)^\s*run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.IgnoreCase))
            {
                if (!IsTextureHelperCommandList(rm.Groups[1].Value.Trim()))
                    return true;
            }
            // A non-skipping IB replacement lets the game's original draw execute; a `handling = skip`
            // section with only `ib = ...` and zero draw calls is a drawless producer stub.
            return !Regex.IsMatch(d.Body, @"(?m)^\s*handling[ \t]*=[ \t]*skip\b", RegexOptions.IgnoreCase)
                && !string.IsNullOrEmpty(d.IndexResource);
        }

        var occupiedPartIbs = curMatches
            .Where(m => HasOwnMeshDraw(m.Draw))
            .Select(m => m.Part.Dx12IbHash)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < curMatches.Count; i++)
        {
            var (draw, part, _, _) = curMatches[i];
            if (draw.IsNullIb || string.IsNullOrWhiteSpace(draw.Body)) continue;

            // Find all vb0 assignments and ensure there is exactly one unconditional top-level `vb0 = <so0Alias>`.
            string? topLevelVb0 = null;
            var firstTopLevelVb0LineIdx = -1;
            var firstDrawIndexedLineIdx = -1;
            var sawNonNullIb = false;
            var allVb0Targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var bodyLines = draw.Body.Replace("\r\n", "\n").Split('\n');
            var depth = 0;
            for (var li = 0; li < bodyLines.Length; li++)
            {
                var st = bodyLines[li].Trim();
                if (st.StartsWith("if ", StringComparison.OrdinalIgnoreCase)) depth++;
                else if (st.Equals("endif", StringComparison.OrdinalIgnoreCase)) depth = Math.Max(0, depth - 1);

                if (!sawNonNullIb && Regex.IsMatch(st, @"^ib[ \t]*=[ \t]*(?!null\b)\S+", RegexOptions.IgnoreCase))
                {
                    sawNonNullIb = true;
                }

                if (firstDrawIndexedLineIdx < 0)
                {
                    if (Regex.IsMatch(st, @"^drawindexed\b", RegexOptions.IgnoreCase))
                    {
                        firstDrawIndexedLineIdx = li;
                    }
                    else if (sawNonNullIb)
                    {
                        var runM = Regex.Match(st, @"^run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.IgnoreCase);
                        if (runM.Success && !IsTextureHelperCommandList(runM.Groups[1].Value.Trim()))
                        {
                            firstDrawIndexedLineIdx = li;
                        }
                    }
                }

                var m = Regex.Match(st, @"^vb0[ 	]*=[ 	]*(?:ref[ 	]+)?([^\s;]+)", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    var tgt = m.Groups[1].Value.Trim();
                    allVb0Targets.Add(tgt);
                    if (depth == 0)
                    {
                        topLevelVb0 = tgt;
                        if (firstTopLevelVb0LineIdx < 0) firstTopLevelVb0LineIdx = li;
                    }
                }
            }

            if (string.IsNullOrEmpty(topLevelVb0) || allVb0Targets.Count != 1) continue;
            if (!so0ProducerByAlias.TryGetValue(topLevelVb0, out var producerVg)) continue;

            // Locate the skin part matching producerVg via KnownDx11VbHashes.
            var producerPart = skin.Parts.FirstOrDefault(p =>
            {
                if (p.PreSkin is null || p.Ranges is not { Count: > 0 }) return false;
                var known = GetEffectiveDx11VbHashes(p);
                return known.Contains(producerVg.Dx11Hash)
                    || (!string.IsNullOrEmpty(producerVg.TexcoordDx11Hash) && known.Contains(producerVg.TexcoordDx11Hash))
                    || (!string.IsNullOrEmpty(producerVg.VlrDx11Hash) && known.Contains(producerVg.VlrDx11Hash));
            });

            if (producerPart is null) continue;

            var alreadyOnProducer = producerPart.Dx12IbHash.Equals(part.Dx12IbHash, StringComparison.OrdinalIgnoreCase);

            // Hybrid section: has its own drawindexed calls BEFORE switching to `vb0 = <so0Alias>` mid-section
            // (e.g. KeytarMiyabi's [TextureOverrideMiyabiArmsA] draws MiyabiArms first, then switches to
            // ib = ResourceMiyabiBodyAIB + vb0 = ResourceBodyVB to draw MiyabiBody in the same pass).
            // Split into: (1) own prefix kept on consumer `part`, and (2) borrowed suffix attached via CrossPartBorrowedDraws.
            if (!alreadyOnProducer
                && firstDrawIndexedLineIdx >= 0
                && firstTopLevelVb0LineIdx > firstDrawIndexedLineIdx
                && !occupiedPartIbs.Contains(producerPart.Dx12IbHash))
            {
                var splitIdx = firstTopLevelVb0LineIdx;
                // Pull back to include an immediately preceding top-level `ib = ...` line that belongs to the borrowed block.
                var probe = splitIdx - 1;
                while (probe > firstDrawIndexedLineIdx)
                {
                    var trimmed = bodyLines[probe].Trim();
                    if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';'))
                    {
                        probe--;
                        continue;
                    }
                    if (Regex.IsMatch(trimmed, @"^ib[ 	]*=", RegexOptions.IgnoreCase))
                    {
                        splitIdx = probe;
                    }
                    break;
                }

                var ownBody = string.Join("\n", bodyLines.Take(splitIdx));
                var borrowedCleanedLines = new List<string>();
                string? borrowedIbRes = null;
                depth = 0;
                for (var li = splitIdx; li < bodyLines.Length; li++)
                {
                    var rawLine = bodyLines[li];
                    var st = rawLine.Trim();
                    if (st.StartsWith("if ", StringComparison.OrdinalIgnoreCase)) depth++;
                    else if (st.Equals("endif", StringComparison.OrdinalIgnoreCase)) depth = Math.Max(0, depth - 1);

                    if (depth == 0 && Regex.IsMatch(st, @"^vb[0-3][ 	]*=", RegexOptions.IgnoreCase))
                    {
                        continue;
                    }
                    if (depth == 0 && borrowedIbRes is null)
                    {
                        var ibM = Regex.Match(st, @"^ib[ 	]*=[ 	]*(?:ref[ 	]+)?([^\s;]+)", RegexOptions.IgnoreCase);
                        if (ibM.Success && !ibM.Groups[1].Value.Equals("null", StringComparison.OrdinalIgnoreCase))
                        {
                            borrowedIbRes = ibM.Groups[1].Value.Trim();
                        }
                    }
                    borrowedCleanedLines.Add(rawLine);
                }

                var producerRangeHybrid = producerPart.Ranges.FirstOrDefault(r => r.FirstIndex == 0) ?? producerPart.Ranges[0];
                var resolvedProducerVgHybrid = ResolveVbGroup(draw, producerPart, vbGroups, texcoordByHash, skin) ?? producerVg;
                var borrowedDraw = draw with
                {
                    Body = string.Join("\n", borrowedCleanedLines),
                    IndexResource = borrowedIbRes ?? draw.IndexResource,
                    InlineVb1Texcoord = null,
                    CrossPartBorrowedDraws = null
                };

                var borrowedList = draw.CrossPartBorrowedDraws is not null
                    ? new List<(IbDrawInfo Draw, CharacterPartProfile ProducerPart, PartDrawRange ProducerRange)>(draw.CrossPartBorrowedDraws)
                    : new List<(IbDrawInfo Draw, CharacterPartProfile ProducerPart, PartDrawRange ProducerRange)>();
                borrowedList.Add((borrowedDraw, producerPart, producerRangeHybrid));

                var ownDraw = draw with
                {
                    Body = ownBody,
                    InlineVb1Texcoord = null,
                    CrossPartBorrowedDraws = borrowedList
                };
                var ownVg = ResolveVbGroup(ownDraw, part, vbGroups, texcoordByHash, skin) ?? curMatches[i].VbGroup;
                curMatches[i] = (ownDraw, part, curMatches[i].Range, ownVg);

                var producerSkipDraw = new IbDrawInfo(
                    draw.SourceIni,
                    draw.SectionName,
                    string.Empty,
                    producerPart.Dx12IbHash,
                    producerRangeHybrid.FirstIndex,
                    producerRangeHybrid.IndexCount,
                    null,
                    null,
                    IsSkipOnlyPreSkinProducer: true);

                var existingProducerNullIdx = curMatches.FindIndex(m =>
                    !HasOwnMeshDraw(m.Draw)
                    && m.Part.Dx12IbHash.Equals(producerPart.Dx12IbHash, StringComparison.OrdinalIgnoreCase)
                    && m.Range.FirstIndex == producerRangeHybrid.FirstIndex);
                if (existingProducerNullIdx < 0)
                {
                    existingProducerNullIdx = curMatches.FindIndex(m =>
                        !HasOwnMeshDraw(m.Draw)
                        && m.Part.Dx12IbHash.Equals(producerPart.Dx12IbHash, StringComparison.OrdinalIgnoreCase));
                }
                if (existingProducerNullIdx >= 0)
                {
                    curMatches[existingProducerNullIdx] = (producerSkipDraw, producerPart, producerRangeHybrid, resolvedProducerVgHybrid);
                }
                else
                {
                    curMatches.Add((producerSkipDraw, producerPart, producerRangeHybrid, resolvedProducerVgHybrid));
                }
                occupiedPartIbs.Add(producerPart.Dx12IbHash);
                continue;
            }

            // Check whether another primary draw already occupies the same consumer IB + first_index
            // (even if MatchDrawToSkin preliminarily placed this borrowed draw onto producerPart due to
            // a polluted KnownDx11Hashes entry or strong VB-hash score).
            var consumerRange = curMatches[i].Range;
            var primaryIdx = curMatches.FindIndex(m =>
                !ReferenceEquals(m.Draw, draw)
                && !m.Draw.IsNullIb
                && !m.Draw.IsSkipOnlyPreSkinProducer
                && !m.Part.Dx12IbHash.Equals(producerPart.Dx12IbHash, StringComparison.OrdinalIgnoreCase)
                && ((m.Part.Dx12IbHash.Equals(part.Dx12IbHash, StringComparison.OrdinalIgnoreCase)
                     && m.Range.FirstIndex == consumerRange.FirstIndex)
                    || (!string.IsNullOrEmpty(draw.Dx11Hash)
                        && m.Draw.Dx11Hash.Equals(draw.Dx11Hash, StringComparison.OrdinalIgnoreCase)
                        && m.Draw.FirstIndex == draw.FirstIndex)));

            if (alreadyOnProducer && primaryIdx < 0) continue;
            if (!alreadyOnProducer && occupiedPartIbs.Contains(producerPart.Dx12IbHash)) continue;

            var resolvedProducerVg = ResolveVbGroup(draw, producerPart, vbGroups, texcoordByHash, skin) ?? producerVg;
            var producerRange = producerPart.Ranges.FirstOrDefault(r => r.FirstIndex == 0) ?? producerPart.Ranges[0];

            // Strip top-level vb0/vb1/vb2/vb3 bindings from the borrowed draw; V3ScheduleEmitter emits native PreSkin + vb1/vb2.
            var cleanedLines = new List<string>();
            depth = 0;
            foreach (var rawLine in bodyLines)
            {
                var st = rawLine.Trim();
                if (st.StartsWith("if ", StringComparison.OrdinalIgnoreCase)) depth++;
                else if (st.Equals("endif", StringComparison.OrdinalIgnoreCase)) depth = Math.Max(0, depth - 1);

                if (depth == 0 && Regex.IsMatch(st, @"^vb[0-3][ 	]*=", RegexOptions.IgnoreCase))
                {
                    continue;
                }
                cleanedLines.Add(rawLine);
            }

            var cleanedDraw = draw with { Body = string.Join("\n", cleanedLines) };

            // Prefer keeping the borrowed draw inside the consumer's shader pass (e.g. opaque Body 73147da4)
            // when a primary draw already occupies that (Dx12IbHash, FirstIndex), while leaving the producer
            // part (e.g. translucent Hair 41ce04eb) as a skip-only PreSkin producer so its SkinnedOut UAV is
            // computed and bound mid-section via per-draw IA override.
            if (primaryIdx >= 0)
            {
                var primary = curMatches[primaryIdx];
                var borrowedList = primary.Draw.CrossPartBorrowedDraws is not null
                    ? new List<(IbDrawInfo Draw, CharacterPartProfile ProducerPart, PartDrawRange ProducerRange)>(primary.Draw.CrossPartBorrowedDraws)
                    : new List<(IbDrawInfo Draw, CharacterPartProfile ProducerPart, PartDrawRange ProducerRange)>();
                borrowedList.Add((cleanedDraw, producerPart, producerRange));
                curMatches[primaryIdx] = (primary.Draw with { CrossPartBorrowedDraws = borrowedList }, primary.Part, primary.Range, primary.VbGroup);

                var producerSkipDraw = new IbDrawInfo(
                    draw.SourceIni,
                    draw.SectionName,
                    string.Empty,
                    producerPart.Dx12IbHash,
                    producerRange.FirstIndex,
                    producerRange.IndexCount,
                    null,
                    null,
                    IsSkipOnlyPreSkinProducer: true);
                curMatches[i] = (producerSkipDraw, producerPart, producerRange, resolvedProducerVg);
                occupiedPartIbs.Add(producerPart.Dx12IbHash);
            }
            else
            {
                curMatches[i] = (cleanedDraw, producerPart, producerRange, resolvedProducerVg);
                occupiedPartIbs.Add(producerPart.Dx12IbHash);
            }
        }
    }

    public static VbGroupInfo? ResolveVbGroup(
        IbDrawInfo draw,
        CharacterPartProfile part,
        List<VbGroupInfo> vbGroups,
        Dictionary<string, (string Ini, string Res, string Body)> texcoordByHash,
        CharacterSkinProfile? skin = null)
    {
        // 1. Exact profile KnownDx11VbHashes + analytical VLR hash match (works even for obfuscated mods!).
        var knownSet = GetEffectiveDx11VbHashes(part);
        if (knownSet.Count > 0)
        {
            bool MatchesVbGroup(VbGroupInfo v) =>
                knownSet.Contains(v.Dx11Hash)
                || (!string.IsNullOrEmpty(v.TexcoordDx11Hash) && knownSet.Contains(v.TexcoordDx11Hash))
                || (!string.IsNullOrEmpty(v.VlrDx11Hash) && knownSet.Contains(v.VlrDx11Hash));

            var byHash = vbGroups.FirstOrDefault(v => v.SourceIni == draw.SourceIni && MatchesVbGroup(v))
                ?? vbGroups.FirstOrDefault(MatchesVbGroup);
            if (byHash is not null)
            {
                var tcHash = knownSet.FirstOrDefault(h => texcoordByHash.ContainsKey(h));
                if (tcHash is not null)
                {
                    var tc = texcoordByHash[tcHash];
                    byHash = byHash with
                    {
                        TexcoordResource = string.IsNullOrEmpty(byHash.TexcoordResource) ? tc.Res : byHash.TexcoordResource,
                        TexcoordSectionBody = tc.Body
                    };
                }
                return byHash;
            }
        }

        // 2. Naming stem match (e.g. TextureOverrideMiyabiHairA -> TextureOverrideMiyabiHairBlend).
        var drawStem = Dx11IniSyntax.ExtractMeshStem(draw.SectionName);
        if (!string.IsNullOrEmpty(drawStem))
        {
            var byStem = vbGroups.FirstOrDefault(v =>
                v.SourceIni == draw.SourceIni
                && Dx11IniSyntax.ExtractMeshStem(v.SectionName).Equals(drawStem, StringComparison.OrdinalIgnoreCase));
            if (byStem is not null) return byStem;
        }

        // 2b. SSMT/XXMI convention where VB section name embeds the DX11 IB hash (e.g. TextureOverride_VB_e7d37ae7_e7d37ae7_Position).
        // Must run BEFORE InlineVb1Texcoord so a hybrid section that borrows another part's vb1 mid-section
        // still resolves to its own IB-matched VB group.
        if (!string.IsNullOrEmpty(draw.Dx11Hash))
        {
            var byIbInName = vbGroups.FirstOrDefault(v =>
                v.SourceIni == draw.SourceIni
                && v.SectionName.Contains(draw.Dx11Hash, StringComparison.OrdinalIgnoreCase));
            if (byIbInName is not null) return byIbInName;
        }

        // 2c. Inline vb1 Texcoord resource match (e.g. SSMT/XXMI draws with vb1 = Resourcee7d37ae7Texcoord).
        if (!string.IsNullOrEmpty(draw.InlineVb1Texcoord))
        {
            var byTexcoord = vbGroups.FirstOrDefault(v =>
                v.SourceIni == draw.SourceIni
                && string.Equals(v.TexcoordResource, draw.InlineVb1Texcoord, StringComparison.OrdinalIgnoreCase));
            if (byTexcoord is not null) return byTexcoord;
        }

        // 3. PartId keyword fallback within same INI (e.g. "Hair", "Body", "Legs", "Wings").
        var byPart = vbGroups.FirstOrDefault(v =>
            v.SourceIni == draw.SourceIni
            && v.SectionName.Contains(part.PartId, StringComparison.OrdinalIgnoreCase));
        if (byPart is not null) return byPart;

        // 4. Single VB group in same INI fallback — never borrow a VB group that explicitly belongs to another part
        // (e.g. a body VB paired with a secondary IB-only trim such as horns/accessories).
        var sameIniVbs = vbGroups.Where(v => v.SourceIni == draw.SourceIni).ToList();
        if (sameIniVbs.Count != 1) return null;
        var candidate = sameIniVbs[0];
        if (skin is not null && IsVbGroupOwnedByAnotherPart(candidate, part, skin))
        {
            return null;
        }
        return candidate;
    }

    private static bool IsVbGroupOwnedByAnotherPart(
        VbGroupInfo candidate,
        CharacterPartProfile targetPart,
        CharacterSkinProfile skin)
    {
        foreach (var other in skin.Parts)
        {
            if (other.PartId.Equals(targetPart.PartId, StringComparison.OrdinalIgnoreCase)) continue;
            var otherKnown = GetEffectiveDx11VbHashes(other);
            if (otherKnown.Count == 0) continue;
            if ((!string.IsNullOrEmpty(candidate.Dx11Hash) && otherKnown.Contains(candidate.Dx11Hash))
                || (!string.IsNullOrEmpty(candidate.TexcoordDx11Hash) && otherKnown.Contains(candidate.TexcoordDx11Hash))
                || (!string.IsNullOrEmpty(candidate.VlrDx11Hash) && otherKnown.Contains(candidate.VlrDx11Hash)))
            {
                return true;
            }
        }
        return false;
    }

    private static Dictionary<string, List<CharacterPartProfile>> BuildSharedAtlasGroups(CharacterSkinProfile skin)
    {
        var result = new Dictionary<string, List<CharacterPartProfile>>(StringComparer.OrdinalIgnoreCase);
        var eligible = skin.Parts
            .Where(p => !p.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase)
                && !p.PartId.Equals("FaceShadow", StringComparison.OrdinalIgnoreCase)
                && p.KnownDx11TextureHashes is { Count: > 0 })
            .ToList();
        if (eligible.Count == 0) return result;

        var parent = new int[eligible.Count];
        for (var i = 0; i < parent.Length; i++) parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int a, int b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra != rb) parent[rb] = ra;
        }

        // Only primary atlas identity slots (Diffuse / LightMap / MaterialMap) prove shared UV atlas membership;
        // exclude global ps-t2 ramp/shadow textures and generic flat ps-t4 normal maps.
        var ownerByAtlasHash = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < eligible.Count; i++)
        {
            var part = eligible[i];
            foreach (var (slotKey, hashes) in part.KnownDx11TextureHashes!)
            {
                var normSlot = Dx11IniSyntax.ResolveTextureSlot(slotKey, part.TextureSlotMap);
                if (normSlot is not ("ps-t3" or "ps-t5" or "ps-t6")) continue;
                foreach (var h in hashes)
                {
                    if (string.IsNullOrWhiteSpace(h)) continue;
                    var key = $"{normSlot}:{h.Trim()}";
                    if (ownerByAtlasHash.TryGetValue(key, out var existingIdx))
                    {
                        Union(existingIdx, i);
                    }
                    else
                    {
                        ownerByAtlasHash[key] = i;
                    }
                }
            }
        }

        var groupsByRoot = new Dictionary<int, List<CharacterPartProfile>>();
        for (var i = 0; i < eligible.Count; i++)
        {
            var root = Find(i);
            if (!groupsByRoot.TryGetValue(root, out var list))
            {
                list = [];
                groupsByRoot[root] = list;
            }
            list.Add(eligible[i]);
        }

        foreach (var list in groupsByRoot.Values)
        {
            foreach (var part in list)
            {
                result[part.PartId] = list;
            }
        }

        return result;
    }

    private static string ExtractHintTokens(string sourcePath, List<ParsedIniDoc> docs)
    {
        var sb = new StringBuilder();
        sb.Append(sourcePath);
        foreach (var d in docs) sb.Append(' ').Append(d.RelativePosixPath);
        return sb.ToString();
    }

    private static VbGroupInfo? TryFindIniSiblingVbGroup(IbDrawInfo draw, List<VbGroupInfo> vbGroups)
    {
        var drawStem = Dx11IniSyntax.ExtractMeshStem(draw.SectionName);
        if (!string.IsNullOrEmpty(drawStem))
        {
            var byStem = vbGroups.FirstOrDefault(v =>
                v.SourceIni == draw.SourceIni
                && Dx11IniSyntax.ExtractMeshStem(v.SectionName).Equals(drawStem, StringComparison.OrdinalIgnoreCase));
            if (byStem is not null) return byStem;
        }

        if (!string.IsNullOrEmpty(draw.Dx11Hash))
        {
            var byIbInName = vbGroups.FirstOrDefault(v =>
                v.SourceIni == draw.SourceIni
                && v.SectionName.Contains(draw.Dx11Hash, StringComparison.OrdinalIgnoreCase));
            if (byIbInName is not null) return byIbInName;
        }

        if (!string.IsNullOrEmpty(draw.InlineVb1Texcoord))
        {
            var byTc = vbGroups.FirstOrDefault(v =>
                v.SourceIni == draw.SourceIni
                && string.Equals(v.TexcoordResource, draw.InlineVb1Texcoord, StringComparison.OrdinalIgnoreCase));
            if (byTc is not null) return byTc;
        }

        return null;
    }

    private static bool IsAdditiveRabbitFxOverlay(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        if (Regex.IsMatch(body, @"^[ \t]*this[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            return false;
        }
        return Regex.IsMatch(
            body,
            @"(?:CommandList\\RabbitFX\\Run|\$\\RabbitFX\\|Resource\\RabbitFX\\|^[ \t]*ps-t1[78][ \t]*=)",
            RegexOptions.Multiline | RegexOptions.IgnoreCase);
    }

    private static bool HeuristicTexSectionConflictsWithPart(string sectionName, string partId)
    {
        if (string.IsNullOrWhiteSpace(sectionName)) return false;
        var s = sectionName;
        var hasFaceToken = Regex.IsMatch(s, @"(?:Face|Head|Eye|Brow|Mouth|Pupil|Iris)", RegexOptions.IgnoreCase);
        var hasBodyOrNonFaceToken = Regex.IsMatch(s, @"(?:Body|Legs|Hair|Weapon|Glow|Dash|Wing|Tail|Skirt|Dress|Shoes|Effect|VFX|FX\b)", RegexOptions.IgnoreCase);
        if (partId.Equals("Face", StringComparison.OrdinalIgnoreCase)
            || partId.Equals("EyeBrows", StringComparison.OrdinalIgnoreCase))
        {
            return hasBodyOrNonFaceToken && !hasFaceToken;
        }
        if (partId.Equals("Hair", StringComparison.OrdinalIgnoreCase))
        {
            var hasHairToken = Regex.IsMatch(s, @"Hair", RegexOptions.IgnoreCase);
            return !hasHairToken && Regex.IsMatch(s, @"(?:Body|Legs|Face|Weapon|Glow|Dash|Effect|VFX)", RegexOptions.IgnoreCase);
        }
        if (partId.Equals("Body", StringComparison.OrdinalIgnoreCase)
            || partId.Equals("Legs", StringComparison.OrdinalIgnoreCase))
        {
            var hasBodyToken = Regex.IsMatch(s, @"(?:Body|Legs|Torso)", RegexOptions.IgnoreCase);
            return !hasBodyToken && Regex.IsMatch(s, @"(?:Face|Head|Dash|Weapon|Effect|VFX)", RegexOptions.IgnoreCase);
        }
        return false;
    }

    private static string? InferTextureSlotFromSectionName(string sectionName, Dictionary<string, string>? slotMap)
    {
        if (sectionName.EndsWith("NormalMap", StringComparison.OrdinalIgnoreCase))
            return Dx11IniSyntax.ResolveTextureSlot("NormalMap", slotMap);
        if (sectionName.EndsWith("LightMap", StringComparison.OrdinalIgnoreCase))
            return Dx11IniSyntax.ResolveTextureSlot("LightMap", slotMap);
        if (sectionName.EndsWith("MaterialMap", StringComparison.OrdinalIgnoreCase))
            return Dx11IniSyntax.ResolveTextureSlot("MaterialMap", slotMap);
        if (sectionName.Contains("Glow", StringComparison.OrdinalIgnoreCase))
            return null;
        if (sectionName.EndsWith("Diffuse", StringComparison.OrdinalIgnoreCase))
            return Dx11IniSyntax.ResolveTextureSlot("Diffuse", slotMap);
        return null;
    }
}
