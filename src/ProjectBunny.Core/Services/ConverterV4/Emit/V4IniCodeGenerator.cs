using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Contracts;
using ProjectBunny.Core.Services.ConverterV4.Graph;

namespace ProjectBunny.Core.Services.ConverterV4.Emit;

internal static class V4IniCodeGenerator
{
    private static readonly JsonSerializerOptions ReportJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static ModSourceVfs BuildNormalizedOverlayVfs(ModExecutionGraph meg)
    {
        NormalizePassiveFlagProbes(meg);

        var overrides = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            var formatted = IniParser.FormatDocument(doc);
            overrides[doc.SourcePath] = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(formatted);
        }

        return meg.Vfs.CreateOverlay(overrides);
    }

    public static (BuiltPackageInfo Built, V4ConversionReport Report) EmitPackage(
        ModExecutionGraph meg,
        ModSourceVfs overlayVfs,
        Dx11MatchedModIr analysis,
        string pkgRoot,
        string shadersDir,
        AutoConvertOptions options)
    {
        // 1. Emit base DX12 v3 Single-PreSkin package via battle-tested profile/mesh/asset pipeline.
        var mergedBoneCeilingByDx12IbHash = ComputeMergedBoneCeilingsByDx12IbHash(meg, analysis);
        var built = V3ScheduleEmitter.EmitPackage(
            overlayVfs,
            analysis,
            pkgRoot,
            shadersDir,
            options,
            preservedCbPatchResources: meg.PreservedCbPatchAliases,
            mergedBoneCeilingByDx12IbHash: mergedBoneCeilingByDx12IbHash.Count > 0 ? mergedBoneCeilingByDx12IbHash : null);

        var outShadersDir = Path.Combine(pkgRoot, "shaders");
        var outMeshesDir = Path.Combine(pkgRoot, "PortMeshes");
        var outTexDir = Path.Combine(pkgRoot, "PortTextures");
        Directory.CreateDirectory(outShadersDir);
        Directory.CreateDirectory(outMeshesDir);
        Directory.CreateDirectory(outTexDir);

        // 2. Materialize all V4 DXC-precompiled retail-signed SM6 `.cso` shader artifacts.
        foreach (var art in meg.PrecompiledShaders)
        {
            var dst = Path.Combine(pkgRoot, art.RelativePackagePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.WriteAllBytes(dst, art.Bytecode);
        }

        var iniText = File.ReadAllText(built.EntryIniPath);

        // Normalize any surviving RHS/expression references to legacy `Resource\ZZMI\<Slot>` (e.g. `@Resource\ZZMI\Diffuse`,
        // `ref Resource\ZZMI\Diffuse`) into native `Resource\PB\<Slot>` so runtime texture probes & alias captures resolve cleanly.
        iniText = Regex.Replace(
            iniText,
            @"(?<![A-Za-z0-9_\\])Resource\\ZZMI\\(Diffuse|NormalMap|LightMap|MaterialMap|GlowMap)\b",
            @"Resource\PB\$1",
            RegexOptions.IgnoreCase);

        // Preserve direct `ps-t7 = ref <MatCapArray>` bindings for Intent B Texture2DArray MatCap overrides
        // (`CommandList\PB\SetTextures` probes `ps-t7->width > 0` for 2D GlowMap SRVs, whereas MatCap arrays bind directly on `ps-t7`).
        if (meg.MatCapArrayResourceNames.Count > 0)
        {
            foreach (var matCapRes in meg.MatCapArrayResourceNames)
            {
                iniText = Regex.Replace(
                    iniText,
                    $@"^([ \t]*)Resource\\PB\\GlowMap[ \t]*=[ \t]*(?:ref[ \t]+)?({Regex.Escape(matCapRes)}\b)",
                    "$1ps-t7 = ref $2",
                    RegexOptions.Multiline | RegexOptions.IgnoreCase);
            }
        }

        // 3. Inject ZZZ 3.x Character Main Color PS ShaderOverrides (`filter_index = 1`) when required by V4 contracts.
        if (meg.RequiresCharColorFilterIndex1)
        {
            iniText = InjectCharacterMainColorShaderFilters(iniText);
        }

        // 4. Inject V4 PreSkin VertexMorphCompute chains (`CustomShader001` -> `Resource044` -> `generic_lbs_skin_raw40_dx12.cso`).
        var extraInjectedBlocks = new StringBuilder();
        var newlyReferencedCallables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newlyReferencedResources = new HashSet<string>(meg.RetainedExtraResourceNames, StringComparer.OrdinalIgnoreCase);

        if (meg.PreSkinMorphChainsByVbHash.Count > 0)
        {
            iniText = ApplyPreSkinMorphChains(
                iniText,
                meg,
                analysis,
                shadersDir,
                outShadersDir,
                extraInjectedBlocks,
                newlyReferencedCallables,
                newlyReferencedResources);
        }

        // 4b. Inject V4 Post-Skin VertexMorphCompute chains (`Skin_Raw` -> [Vb40ToU32] -> `PostMorphCS` -> [U32ToVb40] -> `SkinnedOut`).
        if (meg.PostSkinMorphChainsByVbHash.Count > 0)
        {
            iniText = ApplyPostSkinMorphChains(
                iniText,
                meg,
                analysis,
                shadersDir,
                outShadersDir,
                extraInjectedBlocks,
                newlyReferencedCallables,
                newlyReferencedResources);
        }

        // 4c. Inject V4 Bone-Palette Rewrite Compute chains (`LivePalette` -> `Dx12ToDx11Bones` -> `ModBoneCS` -> `Dx11ToDx12Palette` -> ranged LBS).
        if (meg.BonePaletteRewriteChainsByVbHash.Count > 0)
        {
            iniText = ApplyBonePaletteRewriteChains(
                iniText,
                meg,
                analysis,
                shadersDir,
                outShadersDir,
                extraInjectedBlocks,
                newlyReferencedCallables,
                newlyReferencedResources);
        }

        // 4c-2. Inject V4 Multi-Part Skeleton Assembly Compute chains
        // (`Part_i LivePalette` -> `Dx12ToDx11Bones` -> `SkelBarrier` -> `AssembleCS` -> `Dx11ToDx12Palette` -> native DX12 LBS).
        if (meg.MultiPartSkeletonAssemblyChains.Count > 0)
        {
            iniText = ApplyMultiPartSkeletonAssemblyChains(
                iniText,
                meg,
                analysis,
                shadersDir,
                outShadersDir,
                extraInjectedBlocks);
        }

        // 4d. Inject V4 multi-stage VB-stream (`vb0`/`vb2`) PreSkin Compute chains (sliders, blend-weight lerps, LVD1/LVD2 tables).
        if (meg.VbStreamPreSkinChainsByVbHash.Count > 0)
        {
            iniText = ApplyVbStreamPreSkinChains(
                iniText,
                meg,
                analysis,
                shadersDir,
                outShadersDir,
                outMeshesDir,
                extraInjectedBlocks,
                newlyReferencedCallables,
                newlyReferencedResources);
        }

        // 5. Inject V4 hoisted `[Present]` Offscreen Graphics MRT Bakers (`CustomShader028` + `CommandList088`).
        if (meg.HoistedOffscreenGraphicsBakes.Count > 0)
        {
            iniText = ApplyHoistedOffscreenGraphicsBakes(
                iniText,
                meg,
                extraInjectedBlocks,
                newlyReferencedCallables,
                newlyReferencedResources);
        }

        // 5b. Inject V4 hoisted `[CommandList_PreSkin_*]` Compute RWTexture2D Bakers (e.g. runtime recolor/re-tone CS).
        if (meg.HoistedComputeTextureBakes.Count > 0)
        {
            iniText = ApplyHoistedComputeTextureBakes(
                iniText,
                meg,
                extraInjectedBlocks,
                newlyReferencedCallables,
                newlyReferencedResources);
        }

        // 5c. Inject V4 precompiled SM6 CBV patch Compute Shaders (e.g. runtime material parameter patch CS).
        if (meg.EmittedCbvPatchShaderSections.Count > 0)
        {
            var emittedCbvNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cbvSec in meg.EmittedCbvPatchShaderSections)
            {
                if (emittedCbvNames.Add(cbvSec.Name))
                {
                    extraInjectedBlocks.AppendLine(FormatSingleSection(cbvSec));
                    CollectReferencedSymbolsFromStatements(cbvSec.Statements, newlyReferencedCallables, newlyReferencedResources);
                }
            }
        }

        // 5d. Inject V4 precompiled SM6 caller-bound copy-back VertexMorphCompute Shaders (e.g. Resize/Scale deformers).
        if (meg.EmittedStandaloneMorphShaderSections.Count > 0)
        {
            var emittedMorphNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var morphSec in meg.EmittedStandaloneMorphShaderSections)
            {
                if (emittedMorphNames.Add(morphSec.Name))
                {
                    extraInjectedBlocks.AppendLine(FormatSingleSection(morphSec));
                    CollectReferencedSymbolsFromStatements(morphSec.Statements, newlyReferencedCallables, newlyReferencedResources);
                }
            }
        }

        // 6. Emit any transitive helper CommandLists referenced by V4 PreSkin morph drivers, hoisted bakers,
        //    or emitted sections (e.g. `[Constants]` `post run = CommandList*Startup`).
        var definedSections = CollectDefinedSections(iniText + "\n" + extraInjectedBlocks);
        foreach (Match rm in Regex.Matches(
            iniText,
            @"^[ \t]*(?:(?:pre|post)[ \t]+)?run[ \t]*=[ \t]*(CommandList[^\s;]+)",
            RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            var tgt = rm.Groups[1].Value.Trim();
            if (!tgt.Contains('\\') && !definedSections.Contains(tgt))
            {
                newlyReferencedCallables.Add(tgt);
            }
        }
        EmitMissingReachableCommandLists(
            meg,
            definedSections,
            newlyReferencedCallables,
            newlyReferencedResources,
            extraInjectedBlocks);

        // 7. Emit any missing retained / referenced Resources (Buffer<uint> LUTs, Buffer<float4> deltas, offscreen render_target Texture2Ds, etc.).
        definedSections = CollectDefinedSections(iniText + "\n" + extraInjectedBlocks);
        EmitMissingResources(
            meg,
            definedSections,
            newlyReferencedResources,
            outMeshesDir,
            outTexDir,
            extraInjectedBlocks);

        if (extraInjectedBlocks.Length > 0)
        {
            iniText = iniText.TrimEnd() + Environment.NewLine + Environment.NewLine + extraInjectedBlocks.ToString().TrimEnd() + Environment.NewLine;
        }

        if (meg.EmittedCbvPatchShaderSections.Count > 0)
        {
            iniText = EnsureCbvPatchUavComputeScope(iniText, meg.EmittedCbvPatchShaderSections);
        }

        // 8. Guard shared PureTex sections (e.g. Face / Hair makeup) with `$pb_skin_active == 1` when this mod owns
        //    skin-specific PreSkin meshes, enabling zero-conflict multi-skin coexistence on the same character.
        iniText = ApplySkinActiveGuardToPureTex(iniText);

        // 9. Ensure `$pb_active` lifecycle & any newly referenced `$global` variables are declared in `[Constants]` for strict validation.
        iniText = EnsurePbActiveAndDeclaredGlobals(iniText);

        // Re- stamp header comment to identify Converter V4 Graph Compiler provenance.
        if (iniText.StartsWith("; Auto-converted to Project Bunny DX12 v3 Single-PreSkin", StringComparison.Ordinal))
        {
            iniText = "; Auto-converted to Project Bunny DX12 Native 2.0 (Converter V4 Graph Compiler)"
                      + iniText["; Auto-converted to Project Bunny DX12 v3 Single-PreSkin".Length..];
        }

        File.WriteAllText(built.EntryIniPath, iniText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // 9. Write structured `.conversion-report.json` inside package root.
        var v4Report = new V4ConversionReport(
            CompilerVersion: "4.0.0-native2.0",
            SourcePackage: Path.GetFileName(meg.SourcePath),
            MatchedCharacterId: analysis.SelectedProfile?.Id,
            MatchedSkinId: analysis.SelectedSkin?.SkinId,
            MatchedMeshCount: analysis.Report.MatchedMeshCount,
            UnmatchedMeshCount: analysis.Report.UnmatchedMeshCount,
            PrecompiledSm6ShaderCount: meg.PrecompiledShaders.Count,
            HoistedOffscreenBakeCount: meg.HoistedOffscreenGraphicsBakes.Count,
            PreSkinMorphChainCount: meg.PreSkinMorphChainsByVbHash.Count,
            DebouncedLatchCount: meg.DebouncedLatchCount,
            Shaders: meg.Diagnostics.ShaderDecisions,
            ShaderRegexes: meg.Diagnostics.RegexDecisions,
            Diagnostics: meg.Diagnostics.Entries,
            PostSkinMorphChainCount: meg.PostSkinMorphChainsByVbHash.Count);

        File.WriteAllText(
            Path.Combine(pkgRoot, ".conversion-report.json"),
            JsonSerializer.Serialize(v4Report, ReportJsonOptions),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        return (built, v4Report);
    }

    /// <summary>
    /// Strips <c>match_first_index</c> and <c>match_index_count</c> from passive cross-character presence probes
    /// (sections with no <c>ib</c>, no <c>vb*</c>, no <c>handling = skip</c>, no textures, and no draw calls)
    /// so <see cref="Dx11ModFrontend"/> classifies them as <c>IsFlagOnly</c> rather than unmatched 3D meshes.
    /// </summary>
    private static void NormalizePassiveFlagProbes(ModExecutionGraph meg)
    {
        bool SectionContainsRenderSideEffects(IReadOnlyList<IniStmtNode> stmts, HashSet<string> visitedSections)
        {
            foreach (var st in EnumerateAllStatements(stmts))
            {
                if (st is IniDrawStmt or IniClearStmt)
                {
                    return true;
                }
                if (st is IniRunStmt rs)
                {
                    var tgt = rs.TargetSection.Trim();
                    // External library CommandLists (`CommandList\ZZMI\...`, `CommandListSkinTexture`, etc.) or CustomShaders perform rendering work.
                    if (tgt.Contains('\\')
                        || tgt.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase)
                        || tgt.Equals("CommandListSkinTexture", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                    if (!visitedSections.Add(tgt))
                    {
                        continue;
                    }
                    var found = meg.FindSection(tgt);
                    if (found is null || SectionContainsRenderSideEffects(found.Value.Section.Statements, visitedSections))
                    {
                        return true;
                    }
                }
                else if (st is IniAssignmentStmt a)
                {
                    var k = a.LeftTarget.Trim().ToLowerInvariant();
                    if (k is "ib" or "vb0" or "vb1" or "vb2" or "vb3" or "this" or "handling"
                        || k.StartsWith("ps-t", StringComparison.Ordinal)
                        || k.StartsWith("vs-t", StringComparison.Ordinal)
                        || k.StartsWith("cs-t", StringComparison.Ordinal)
                        || k.StartsWith("cs-u", StringComparison.Ordinal)
                        || k.StartsWith(@"resource\", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        bool SectionAssignsAnyVariable(IReadOnlyList<IniStmtNode> stmts, HashSet<string> visitedSections)
        {
            foreach (var st in EnumerateAllStatements(stmts))
            {
                if (st is IniAssignmentStmt a && a.LeftTarget.TrimStart().StartsWith('$'))
                {
                    return true;
                }
                if (st is IniRunStmt rs)
                {
                    var tgt = rs.TargetSection.Trim();
                    if (!tgt.Contains('\\')
                        && !tgt.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase)
                        && visitedSections.Add(tgt))
                    {
                        var found = meg.FindSection(tgt);
                        if (found is not null && SectionAssignsAnyVariable(found.Value.Section.Statements, visitedSections))
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        // Collect all DX11 hashes that own active 3D mesh/texture/skip overrides so empty ZZMI subpart sections
        // (e.g. `[TextureOverrideLyndverneBodyB]` with only `hash` + `match_first_index`) are never mistaken for cross-character flag probes.
        var hashesWithRenderSideEffects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections.Where(s => s.Kind == IniSectionKind.TextureOverride))
            {
                var hashAssign = sec.Statements.OfType<IniAssignmentStmt>()
                    .FirstOrDefault(a => a.LeftTarget.Equals("hash", StringComparison.OrdinalIgnoreCase));
                var rawHash = (hashAssign?.CleanTargetExpr ?? hashAssign?.RightRawValue)?.Trim();
                if (string.IsNullOrEmpty(rawHash)) continue;

                var visitedCheck = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sec.Name };
                if (SectionContainsRenderSideEffects(sec.Statements, visitedCheck))
                {
                    hashesWithRenderSideEffects.Add(rawHash);
                }
            }
        }

        foreach (var doc in meg.Documents.ToList())
        {
            foreach (var sec in doc.Sections.Where(s => s.Kind == IniSectionKind.TextureOverride).ToList())
            {
                var hasRangeFilter = sec.Statements.OfType<IniAssignmentStmt>().Any(a =>
                {
                    var k = a.LeftTarget.Trim().ToLowerInvariant();
                    return k is "match_first_index" or "match_index_count";
                });
                if (!hasRangeFilter)
                {
                    continue;
                }

                var hashAssign = sec.Statements.OfType<IniAssignmentStmt>()
                    .FirstOrDefault(a => a.LeftTarget.Equals("hash", StringComparison.OrdinalIgnoreCase));
                var secHash = (hashAssign?.CleanTargetExpr ?? hashAssign?.RightRawValue)?.Trim();
                if (!string.IsNullOrEmpty(secHash) && hashesWithRenderSideEffects.Contains(secHash))
                {
                    continue;
                }

                var visitedRender = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sec.Name };
                var visitedVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sec.Name };
                var isPassiveProbe = !SectionContainsRenderSideEffects(sec.Statements, visitedRender)
                                     && SectionAssignsAnyVariable(sec.Statements, visitedVars);

                if (isPassiveProbe)
                {
                    var cleaned = sec.Statements
                        .Where(s => !(s is IniAssignmentStmt a
                                      && (a.LeftTarget.Equals("match_first_index", StringComparison.OrdinalIgnoreCase)
                                          || a.LeftTarget.Equals("match_index_count", StringComparison.OrdinalIgnoreCase)
                                          || a.LeftTarget.Equals("match_priority", StringComparison.OrdinalIgnoreCase))))
                        .ToList();
                    meg.ReplaceSectionStatements(sec, cleaned);
                }
            }
        }
    }

    private static string InjectCharacterMainColorShaderFilters(string iniText)
    {
        var sb = new StringBuilder();
        foreach (var contract in ZzzShaderContractCatalog.CharacterMainColorShaders)
        {
            if (Regex.IsMatch(iniText, $@"^[ \t]*hash[ \t]*=[ \t]*{Regex.Escape(contract.ShaderHash)}\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                continue;
            }
            sb.AppendLine($"[{contract.SectionName}]");
            sb.AppendLine($"hash = {contract.ShaderHash}");
            sb.AppendLine("allow_duplicate_hash = true");
            sb.AppendLine($"filter_index = {contract.FilterIndex}");
            sb.AppendLine();
        }

        if (sb.Length == 0)
        {
            return iniText;
        }

        var markerIdx = iniText.IndexOf("[ShaderOverride_PS_CharOutline]", StringComparison.OrdinalIgnoreCase);
        if (markerIdx >= 0)
        {
            return iniText[..markerIdx] + sb + iniText[markerIdx..];
        }
        return sb + iniText;
    }

    private static string ApplyPreSkinMorphChains(
        string iniText,
        ModExecutionGraph meg,
        Dx11MatchedModIr analysis,
        string shadersDir,
        string outShadersDir,
        StringBuilder extraBlocks,
        HashSet<string> newlyReferencedCallables,
        HashSet<string> newlyReferencedResources)
    {
        foreach (var (vbHash, chain) in meg.PreSkinMorphChainsByVbHash)
        {
            var matched = analysis.MatchedDraws
                .Where(m => m.VbGroup is not null
                            && m.Part?.PreSkin is not null
                            && m.VbGroup.Dx11Hash.Equals(vbHash, StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => m.Draw.IsNullIb ? 1 : 0)
                .FirstOrDefault();
            if (matched.Part?.PreSkin is null)
            {
                continue;
            }

            var partId = matched.Part.PartId;
            var skinSecName = $"CustomShader_{partId}_Skin";
            var preSkinCmdName = $"CommandList_PreSkin_{partId}";

            var skinSecRx = new Regex(
                $@"^\[{Regex.Escape(skinSecName)}\][ \t]*\r?\n(?<body>.*?)(?=^\[|\z)",
                RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
            var skinMatch = skinSecRx.Match(iniText);
            if (!skinMatch.Success)
            {
                continue;
            }

            var skinBody = skinMatch.Groups["body"].Value;
            var skinKv = Dx11IniSyntax.ParseAssignments(skinBody);
            if (!skinKv.TryGetValue("cs-t1", out var blendRes)
                || !skinKv.TryGetValue("cs-t2", out var paletteRes)
                || !skinKv.TryGetValue("cs-u0", out var skinnedOutRes)
                || !skinKv.TryGetValue("dispatch", out var dispatchArgs))
            {
                continue;
            }

            var restShaderCso = skinKv.GetValueOrDefault("cs", "shaders\\generic_lbs_skin_dx12.cso");
            var is1Bone = restShaderCso.Contains("1bone", StringComparison.OrdinalIgnoreCase);
            var morphedShaderFile = chain.UsesRaw40SkinShader
                ? (is1Bone ? "generic_1bone_skin_raw40_dx12.cso" : "generic_lbs_skin_raw40_dx12.cso")
                : Path.GetFileName(restShaderCso.Replace('\\', '/'));

            var srcBundledMorphed = Path.Combine(shadersDir, morphedShaderFile);
            if (File.Exists(srcBundledMorphed))
            {
                File.Copy(srcBundledMorphed, Path.Combine(outShadersDir, morphedShaderFile), overwrite: true);
            }

            var restSecName = $"{skinSecName}_Rest";
            var morphedSecName = $"{skinSecName}_Morphed";

            var replacementSkinSecs = new StringBuilder();
            replacementSkinSecs.AppendLine($"[{restSecName}]");
            replacementSkinSecs.Append(skinBody.TrimEnd()).AppendLine().AppendLine();

            replacementSkinSecs.AppendLine($"[{morphedSecName}]");
            replacementSkinSecs.AppendLine($"cs = shaders\\{morphedShaderFile}");
            replacementSkinSecs.AppendLine($"cs-t0 = {chain.MorphedOutputResource}");
            replacementSkinSecs.AppendLine($"cs-t1 = {blendRes}");
            replacementSkinSecs.AppendLine($"cs-t2 = {paletteRes}");
            replacementSkinSecs.AppendLine($"cs-u0 = {skinnedOutRes}");
            replacementSkinSecs.AppendLine($"dispatch = {dispatchArgs}");
            replacementSkinSecs.AppendLine();

            iniText = skinSecRx.Replace(iniText, replacementSkinSecs.ToString(), 1);

            // Emit Morphed UAV Buffer (`[Resource044]`) & Precompiled SM6 Morph CustomShader (`[CustomShader001]`).
            if (chain.EmittedMorphedBufferSection is not null)
            {
                extraBlocks.AppendLine(FormatSingleSection(chain.EmittedMorphedBufferSection));
            }
            foreach (var mSec in chain.EmittedMorphShaderSections)
            {
                extraBlocks.AppendLine(FormatSingleSection(mSec));
                CollectReferencedSymbolsFromStatements(mSec.Statements, newlyReferencedCallables, newlyReferencedResources);
            }
            newlyReferencedResources.Add(chain.BasePositionResource);

            // Replace `run = CustomShader_<Part>_Skin` inside `[CommandList_PreSkin_<Part>]` with the V4 morph driver schedule.
            var driverDoc = new IniDocumentNode("driver.ini", string.Empty, null, [],
                [new IniSectionNode("Tmp", IniSectionKind.CommandList, 0, 0, chain.PreSkinDriverStatements)], []);
            var driverLines = IniParser.FormatDocument(driverDoc)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Where(l => !l.Equals("[Tmp]", StringComparison.OrdinalIgnoreCase))
                .Select(l => l
                    .Replace("__PB_PRESKIN_REST__", restSecName, StringComparison.Ordinal)
                    .Replace("__PB_PRESKIN_MORPHED__", morphedSecName, StringComparison.Ordinal))
                .ToList();

            CollectReferencedSymbolsFromStatements(chain.PreSkinDriverStatements, newlyReferencedCallables, newlyReferencedResources);
            newlyReferencedCallables.Remove("__PB_PRESKIN_REST__");
            newlyReferencedCallables.Remove("__PB_PRESKIN_MORPHED__");

            var preSkinCmdRx = new Regex(
                $@"^(\[{Regex.Escape(preSkinCmdName)}\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)",
                RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
            iniText = preSkinCmdRx.Replace(iniText, m =>
            {
                var body = m.Groups["body"].Value;
                var replacedBody = Regex.Replace(
                    body,
                    $@"^[ \t]*run[ \t]*=[ \t]*{Regex.Escape(skinSecName)}\b[^\r\n]*",
                    string.Join(Environment.NewLine, driverLines),
                    RegexOptions.Multiline | RegexOptions.IgnoreCase);
                return m.Groups[1].Value + replacedBody;
            }, 1);
        }

        return iniText;
    }

    private static string ApplyPostSkinMorphChains(
        string iniText,
        ModExecutionGraph meg,
        Dx11MatchedModIr analysis,
        string shadersDir,
        string outShadersDir,
        StringBuilder extraBlocks,
        HashSet<string> newlyReferencedCallables,
        HashSet<string> newlyReferencedResources)
    {
        foreach (var (vbHash, chain) in meg.PostSkinMorphChainsByVbHash)
        {
            var matched = analysis.MatchedDraws
                .Where(m => m.VbGroup is not null
                            && m.Part?.PreSkin is not null
                            && m.VbGroup.Dx11Hash.Equals(vbHash, StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => m.Draw.IsNullIb ? 1 : 0)
                .FirstOrDefault();
            if (matched.Part?.PreSkin is null)
            {
                continue;
            }

            var partId = matched.Part.PartId;
            var skinSecName = $"CustomShader_{partId}_Skin";
            var preSkinCmdName = $"CommandList_PreSkin_{partId}";
            var preSkinTexOverrideName = $"TextureOverride_PreSkin_{partId}";

            // Determine authoritative `cs_preskin_output_resource` name (normally `Resource_<Part>_SkinnedOut`).
            var skinnedOutRes = $"Resource_{partId}_SkinnedOut";
            var preSkinOvRx = new Regex(
                $@"^\[{Regex.Escape(preSkinTexOverrideName)}\][ \t]*\r?\n(?<body>.*?)(?=^\[|\z)",
                RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
            var ovMatch = preSkinOvRx.Match(iniText);
            if (ovMatch.Success)
            {
                var ovKv = Dx11IniSyntax.ParseAssignments(ovMatch.Groups["body"].Value);
                if (ovKv.TryGetValue("cs_preskin_output_resource", out var outRes) && !string.IsNullOrWhiteSpace(outRes))
                {
                    skinnedOutRes = outRes.Trim();
                }
            }

            // Determine authoritative vertex count from `[Resource_<Part>_SkinnedOut]` (`array = N`), falling back to chain.VertexCount.
            var vertexCount = chain.VertexCount;
            var outResRx = new Regex(
                $@"^\[{Regex.Escape(skinnedOutRes)}\][ \t]*\r?\n(?<body>.*?)(?=^\[|\z)",
                RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
            var outResMatch = outResRx.Match(iniText);
            if (outResMatch.Success)
            {
                var outKv = Dx11IniSyntax.ParseAssignments(outResMatch.Groups["body"].Value);
                if (outKv.TryGetValue("array", out var arrStr) && int.TryParse(arrStr, out var arrCount) && arrCount > 0)
                {
                    vertexCount = arrCount;
                }
            }

            if (vertexCount <= 0)
            {
                continue;
            }

            var dispatch64 = (vertexCount + 63) / 64;
            var skinnedRawRes = $"Resource_{partId}_SkinnedRaw";
            extraBlocks.AppendLine($"[{skinnedRawRes}]");
            extraBlocks.AppendLine("type = RWStructuredBuffer");
            extraBlocks.AppendLine("stride = 40");
            extraBlocks.AppendLine($"array = {vertexCount}");
            extraBlocks.AppendLine("compute_scope = command_list");
            extraBlocks.AppendLine("compute_full_write = 1");
            extraBlocks.AppendLine();

            var postSteps = new List<string>();
            string postMorphInRes;
            if (chain.InputNeedsVb40ToU32Bridge)
            {
                const string bridgeInFile = "generic_vb40_to_u32_dx12.cso";
                var srcIn = Path.Combine(shadersDir, bridgeInFile);
                if (File.Exists(srcIn))
                {
                    File.Copy(srcIn, Path.Combine(outShadersDir, bridgeInFile), overwrite: true);
                }

                var skinnedU32Res = $"Resource_{partId}_SkinnedU32";
                extraBlocks.AppendLine($"[{skinnedU32Res}]");
                extraBlocks.AppendLine("type = RWBuffer");
                extraBlocks.AppendLine("format = R32_UINT");
                extraBlocks.AppendLine($"array = {vertexCount * 10}");
                extraBlocks.AppendLine("compute_scope = command_list");
                extraBlocks.AppendLine("compute_full_write = 1");
                extraBlocks.AppendLine();

                var bridgeInSec = $"CustomShader_{partId}_Vb40ToU32";
                extraBlocks.AppendLine($"[{bridgeInSec}]");
                extraBlocks.AppendLine($@"cs = shaders\{bridgeInFile}");
                extraBlocks.AppendLine($"cs-t0 = {skinnedRawRes}");
                extraBlocks.AppendLine($"cs-u0 = {skinnedU32Res}");
                extraBlocks.AppendLine($"dispatch = {dispatch64}, 1, 1");
                extraBlocks.AppendLine();

                postSteps.Add($"run = {bridgeInSec}");
                postMorphInRes = skinnedU32Res;
            }
            else
            {
                postMorphInRes = skinnedRawRes;
            }

            string postMorphOutRes;
            string? bridgeOutSec = null;
            if (chain.OutputNeedsU32ToVb40Bridge)
            {
                const string bridgeOutFile = "generic_u32_to_vb40_dx12.cso";
                var srcOut = Path.Combine(shadersDir, bridgeOutFile);
                if (File.Exists(srcOut))
                {
                    File.Copy(srcOut, Path.Combine(outShadersDir, bridgeOutFile), overwrite: true);
                }

                var postMorphU32Res = $"Resource_{partId}_PostMorphU32";
                extraBlocks.AppendLine($"[{postMorphU32Res}]");
                extraBlocks.AppendLine("type = RWBuffer");
                extraBlocks.AppendLine("format = R32_UINT");
                extraBlocks.AppendLine($"array = {vertexCount * 10}");
                extraBlocks.AppendLine("compute_scope = command_list");
                extraBlocks.AppendLine("compute_full_write = 1");
                extraBlocks.AppendLine();

                bridgeOutSec = $"CustomShader_{partId}_U32ToVb40";
                extraBlocks.AppendLine($"[{bridgeOutSec}]");
                extraBlocks.AppendLine($@"cs = shaders\{bridgeOutFile}");
                extraBlocks.AppendLine($"cs-t0 = {postMorphU32Res}");
                extraBlocks.AppendLine($"cs-u0 = {skinnedOutRes}");
                extraBlocks.AppendLine($"dispatch = {dispatch64}, 1, 1");
                extraBlocks.AppendLine();

                postMorphOutRes = postMorphU32Res;
            }
            else
            {
                postMorphOutRes = skinnedOutRes;
            }

            // Emit the precompiled SM6 Post-Skin Morph CustomShader section with concrete input/output bindings.
            var formattedMorphSec = FormatSingleSection(chain.EmittedMorphShaderSection)
                .Replace("__PB_POSTMORPH_IN__", postMorphInRes, StringComparison.Ordinal)
                .Replace("__PB_POSTMORPH_OUT__", postMorphOutRes, StringComparison.Ordinal);
            extraBlocks.AppendLine(formattedMorphSec);
            CollectReferencedSymbolsFromStatements(chain.EmittedMorphShaderSection.Statements, newlyReferencedCallables, newlyReferencedResources);
            foreach (var reqRes in chain.RequiredExtraResources)
            {
                newlyReferencedResources.Add(reqRes);
            }

            postSteps.Add($"run = {chain.MorphCustomShaderName}");
            if (bridgeOutSec is not null)
            {
                postSteps.Add($"run = {bridgeOutSec}");
            }

            var preSkinCmdRx = new Regex(
                $@"^(\[{Regex.Escape(preSkinCmdName)}\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)",
                RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);

            if (string.IsNullOrWhiteSpace(chain.GuardConditionExpr))
            {
                // Unconditional Post-Skin Morph: redirect all skin CS variants for this part (`CustomShader_<Part>_Skin*`)
                // from `cs-u0 = Resource_<Part>_SkinnedOut` to `cs-u0 = Resource_<Part>_SkinnedRaw`, then append post-morph chain.
                var anySkinSecRx = new Regex(
                    $@"^(\[{Regex.Escape(skinSecName)}(?:_(?:Rest|Morphed))?\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)",
                    RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
                iniText = anySkinSecRx.Replace(iniText, m =>
                {
                    var body = Regex.Replace(
                        m.Groups["body"].Value,
                        $@"^([ \t]*cs-u0[ \t]*=[ \t]*){Regex.Escape(skinnedOutRes)}\b",
                        $"$1{skinnedRawRes}",
                        RegexOptions.Multiline | RegexOptions.IgnoreCase);
                    return m.Groups[1].Value + body;
                });

                iniText = preSkinCmdRx.Replace(iniText, m =>
                {
                    var body = m.Groups["body"].Value.TrimEnd();
                    return m.Groups[1].Value + body + Environment.NewLine
                           + string.Join(Environment.NewLine, postSteps) + Environment.NewLine + Environment.NewLine;
                }, 1);
            }
            else
            {
                // Conditional Post-Skin Morph (user toggle): preserve direct `CustomShader_<Part>_Skin` for the `else` path
                // and emit a raw-output twin `CustomShader_<Part>_Skin_Raw` for the guarded post-morph path.
                var skinSecRx = new Regex(
                    $@"^\[{Regex.Escape(skinSecName)}\][ \t]*\r?\n(?<body>.*?)(?=^\[|\z)",
                    RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
                var skinMatch = skinSecRx.Match(iniText);
                if (!skinMatch.Success)
                {
                    continue;
                }

                var skinRawSecName = $"{skinSecName}_Raw";
                var skinRawBody = Regex.Replace(
                    skinMatch.Groups["body"].Value,
                    $@"^([ \t]*cs-u0[ \t]*=[ \t]*){Regex.Escape(skinnedOutRes)}\b",
                    $"$1{skinnedRawRes}",
                    RegexOptions.Multiline | RegexOptions.IgnoreCase);
                extraBlocks.AppendLine($"[{skinRawSecName}]");
                extraBlocks.AppendLine(skinRawBody.TrimEnd());
                extraBlocks.AppendLine();

                var conditionalSchedule = new StringBuilder();
                conditionalSchedule.AppendLine($"if {chain.GuardConditionExpr}");
                conditionalSchedule.AppendLine($"    run = {skinRawSecName}");
                foreach (var step in postSteps)
                {
                    conditionalSchedule.AppendLine($"    {step}");
                }
                conditionalSchedule.AppendLine("else");
                conditionalSchedule.AppendLine($"    run = {skinSecName}");
                conditionalSchedule.Append("endif");

                iniText = preSkinCmdRx.Replace(iniText, m =>
                {
                    var replacedBody = Regex.Replace(
                        m.Groups["body"].Value,
                        $@"^[ \t]*run[ \t]*=[ \t]*{Regex.Escape(skinSecName)}\b[^\r\n]*",
                        conditionalSchedule.ToString(),
                        RegexOptions.Multiline | RegexOptions.IgnoreCase);
                    return m.Groups[1].Value + replacedBody;
                }, 1);
            }
        }

        return iniText;
    }

    private static string ApplyBonePaletteRewriteChains(
        string iniText,
        ModExecutionGraph meg,
        Dx11MatchedModIr analysis,
        string shadersDir,
        string outShadersDir,
        StringBuilder extraBlocks,
        HashSet<string> newlyReferencedCallables,
        HashSet<string> newlyReferencedResources)
    {
        foreach (var (vbHash, chain) in meg.BonePaletteRewriteChainsByVbHash)
        {
            if (chain.Passes.Count == 0)
            {
                continue;
            }

            var matchedParts = analysis.MatchedDraws
                .Where(m => m.VbGroup is not null
                            && m.Part?.PreSkin is not null
                            && m.VbGroup.Dx11Hash.Equals(vbHash, StringComparison.OrdinalIgnoreCase))
                .Select(m => m.Part!)
                .GroupBy(p => p.PartId, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            foreach (var matchedPart in matchedParts)
            {
                var partId = matchedPart.PartId;
                var skinSecName = $"CustomShader_{partId}_Skin";
                var preSkinCmdName = $"CommandList_PreSkin_{partId}";

                var skinSecRx = new Regex(
                    $@"^\[{Regex.Escape(skinSecName)}\][ \t]*\r?\n(?<body>.*?)(?=^\[|\z)",
                    RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
                var skinMatch = skinSecRx.Match(iniText);
                if (!skinMatch.Success)
                {
                    continue;
                }

                var skinKv = Dx11IniSyntax.ParseAssignments(skinMatch.Groups["body"].Value);
                if (!skinKv.TryGetValue("cs-t0", out var posRes)
                    || !skinKv.TryGetValue("cs-t1", out var blendRes)
                    || !skinKv.TryGetValue("cs-t2", out var paletteRes)
                    || !skinKv.TryGetValue("cs-u0", out var skinnedOutRes))
                {
                    continue;
                }

                iniText = ApplyBonePaletteRewriteChainToPart(
                    iniText,
                    chain,
                    partId,
                    skinSecName,
                    preSkinCmdName,
                    posRes,
                    blendRes,
                    paletteRes,
                    skinnedOutRes,
                    shadersDir,
                    outShadersDir,
                    extraBlocks,
                    newlyReferencedCallables,
                    newlyReferencedResources);
            }
        }

        return iniText;
    }

    private static string ApplyBonePaletteRewriteChainToPart(
        string iniText,
        V4BonePaletteRewriteChain chain,
        string partId,
        string skinSecName,
        string preSkinCmdName,
        string posRes,
        string blendRes,
        string paletteRes,
        string skinnedOutRes,
        string shadersDir,
        string outShadersDir,
        StringBuilder extraBlocks,
        HashSet<string> newlyReferencedCallables,
        HashSet<string> newlyReferencedResources)
    {
        {

            foreach (var helperCso in new[]
                     {
                         "generic_dx12_palette_to_dx11_bones.cso",
                         "generic_dx11_bones_to_dx12_palette.cso",
                         "generic_lbs_skin_range_dx12.cso"
                     })
            {
                var src = Path.Combine(shadersDir, helperCso);
                if (File.Exists(src))
                {
                    File.Copy(src, Path.Combine(outShadersDir, helperCso), overwrite: true);
                }
            }

            var maxBones = Math.Clamp(chain.MaxBoneSlots, 128, 512);
            var float4Count = maxBones * 3;
            var boneDispatch = (maxBones + 63) / 64;

            var dx11OrigRes = $"Resource_{partId}_Dx11OrigBones";
            var dx11OutRes = $"Resource_{partId}_Dx11BonesOut";
            var modPaletteRes = $"Resource_{partId}_ModPalette";
            var toDx11Sec = $"CustomShader_{partId}_Dx12ToDx11Bones";
            var toDx12Sec = $"CustomShader_{partId}_Dx11ToDx12Palette";

            extraBlocks.AppendLine($"[{dx11OrigRes}]");
            extraBlocks.AppendLine("type = RWBuffer");
            extraBlocks.AppendLine("format = DXGI_FORMAT_R32G32B32A32_FLOAT");
            extraBlocks.AppendLine($"array = {float4Count}");
            extraBlocks.AppendLine("compute_scope = command_list");
            extraBlocks.AppendLine("compute_full_write = 1");
            extraBlocks.AppendLine();

            extraBlocks.AppendLine($"[{dx11OutRes}]");
            extraBlocks.AppendLine("type = RWBuffer");
            extraBlocks.AppendLine("format = DXGI_FORMAT_R32G32B32A32_FLOAT");
            extraBlocks.AppendLine($"array = {float4Count}");
            extraBlocks.AppendLine("compute_scope = command_list");
            extraBlocks.AppendLine("compute_full_write = 1");
            extraBlocks.AppendLine();

            extraBlocks.AppendLine($"[{modPaletteRes}]");
            extraBlocks.AppendLine("type = RWStructuredBuffer");
            extraBlocks.AppendLine("stride = 64");
            extraBlocks.AppendLine($"array = {maxBones}");
            extraBlocks.AppendLine("compute_scope = command_list");
            extraBlocks.AppendLine("compute_full_write = 1");
            extraBlocks.AppendLine();

            extraBlocks.AppendLine($"[{toDx11Sec}]");
            extraBlocks.AppendLine("cs = shaders\\generic_dx12_palette_to_dx11_bones.cso");
            extraBlocks.AppendLine($"cs-t0 = {paletteRes}");
            extraBlocks.AppendLine($"cs-u0 = {dx11OrigRes}");
            extraBlocks.AppendLine($"cs-u1 = {dx11OutRes}");
            extraBlocks.AppendLine($"dispatch = {boneDispatch}, 1, 1");
            extraBlocks.AppendLine();

            extraBlocks.AppendLine($"[{toDx12Sec}]");
            extraBlocks.AppendLine("cs = shaders\\generic_dx11_bones_to_dx12_palette.cso");
            extraBlocks.AppendLine($"cs-t0 = {dx11OutRes}");
            extraBlocks.AppendLine($"cs-u0 = {modPaletteRes}");
            extraBlocks.AppendLine($"dispatch = {boneDispatch}, 1, 1");
            extraBlocks.AppendLine();

            var emittedRewriteShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var scheduleLines = new List<string>();

            for (var pIdx = 0; pIdx < chain.Passes.Count; pIdx++)
            {
                var pass = chain.Passes[pIdx];
                var rangeDispatch = (pass.VertexCount + 63) / 64;
                var rangeSecName = $"CustomShader_{partId}_SkinRange_{pIdx}";
                var activePalette = paletteRes;

                if (pass.UsesRewrittenPalette && pass.EmittedRewriteShaderSection is not null)
                {
                    var rwSec = pass.EmittedRewriteShaderSection;
                    if (emittedRewriteShaders.Add(rwSec.Name))
                    {
                        var formatted = FormatSingleSection(rwSec)
                            .Replace("__PB_DX11_ORIG_BONES__", dx11OrigRes, StringComparison.Ordinal)
                            .Replace("__PB_DX11_OUT_BONES__", dx11OutRes, StringComparison.Ordinal);
                        extraBlocks.AppendLine(formatted);
                        CollectReferencedSymbolsFromStatements(rwSec.Statements, newlyReferencedCallables, newlyReferencedResources);
                        newlyReferencedResources.Remove("__PB_DX11_ORIG_BONES__");
                        newlyReferencedResources.Remove("__PB_DX11_OUT_BONES__");
                    }

                    foreach (var extraRes in pass.RequiredExtraResources)
                    {
                        newlyReferencedResources.Add(extraRes);
                    }

                    scheduleLines.Add($"run = {toDx11Sec}");
                    scheduleLines.Add($"run = {rwSec.Name}");
                    scheduleLines.Add($"run = {toDx12Sec}");
                    activePalette = modPaletteRes;
                }

                extraBlocks.AppendLine($"[{rangeSecName}]");
                extraBlocks.AppendLine("cs = shaders\\generic_lbs_skin_range_dx12.cso");
                extraBlocks.AppendLine($"cs-t0 = {posRes}");
                extraBlocks.AppendLine($"cs-t1 = {blendRes}");
                extraBlocks.AppendLine($"cs-t2 = {activePalette}");
                extraBlocks.AppendLine($"cs-u0 = {skinnedOutRes}");
                extraBlocks.AppendLine($"dispatch = {rangeDispatch}, 1, 1");
                extraBlocks.AppendLine();

                scheduleLines.Add($"x89 = {pass.StartVertex}");
                scheduleLines.Add($"y89 = {pass.VertexCount}");
                scheduleLines.Add($"run = {rangeSecName}");
            }

            scheduleLines.Add("x89 = 0");
            scheduleLines.Add("y89 = 0");

            var preSkinCmdRx = new Regex(
                $@"^(\[{Regex.Escape(preSkinCmdName)}\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)",
                RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
            iniText = preSkinCmdRx.Replace(iniText, m =>
            {
                var replacedBody = Regex.Replace(
                    m.Groups["body"].Value,
                    $@"^[ \t]*run[ \t]*=[ \t]*{Regex.Escape(skinSecName)}\b[^\r\n]*",
                    string.Join(Environment.NewLine, scheduleLines),
                    RegexOptions.Multiline | RegexOptions.IgnoreCase);
                return m.Groups[1].Value + replacedBody;
            }, 1);
        }

        return iniText;
    }

    private static string ApplyVbStreamPreSkinChains(
        string iniText,
        ModExecutionGraph meg,
        Dx11MatchedModIr analysis,
        string shadersDir,
        string outShadersDir,
        string outMeshesDir,
        StringBuilder extraBlocks,
        HashSet<string> newlyReferencedCallables,
        HashSet<string> newlyReferencedResources)
    {
        foreach (var (vbHash, chain) in meg.VbStreamPreSkinChainsByVbHash)
        {
            var matched = analysis.MatchedDraws
                .Where(m => m.VbGroup is not null
                            && m.Part?.PreSkin is not null
                            && m.VbGroup.Dx11Hash.Equals(vbHash, StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => m.Draw.IsNullIb ? 1 : 0)
                .FirstOrDefault();
            if (matched.Part?.PreSkin is null)
            {
                continue;
            }

            var partId = matched.Part.PartId;
            var skinSecName = $"CustomShader_{partId}_Skin";
            var preSkinCmdName = $"CommandList_PreSkin_{partId}";

            var skinSecRx = new Regex(
                $@"^\[{Regex.Escape(skinSecName)}\][ \t]*\r?\n(?<body>.*?)(?=^\[|\z)",
                RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
            var skinMatch = skinSecRx.Match(iniText);
            if (!skinMatch.Success)
            {
                continue;
            }

            var skinBody = skinMatch.Groups["body"].Value;
            var skinKv = Dx11IniSyntax.ParseAssignments(skinBody);
            if (!skinKv.TryGetValue("cs-t1", out var blendRes)
                || !skinKv.TryGetValue("cs-t2", out var paletteRes)
                || !skinKv.TryGetValue("cs-u0", out var skinnedOutRes)
                || !skinKv.TryGetValue("dispatch", out var dispatchArgs))
            {
                continue;
            }

            var restShaderCso = skinKv.GetValueOrDefault("cs", "shaders\\generic_lbs_skin_dx12.cso");
            var is1Bone = restShaderCso.Contains("1bone", StringComparison.OrdinalIgnoreCase);
            var streamSkinShaderFile = is1Bone ? "generic_1bone_skin_raw40_dx12.cso" : "generic_lbs_skin_raw40_dx12.cso";
            var srcSkin = Path.Combine(shadersDir, streamSkinShaderFile);
            if (File.Exists(srcSkin))
            {
                File.Copy(srcSkin, Path.Combine(outShadersDir, streamSkinShaderFile), overwrite: true);
            }

            // Copy typed R32_UINT clones of static vb0/vb2 source files into PortMeshes\ with unique safe names.
            var posOutName = $"v4_{chain.SafeStem}_vb0_u32.buf";
            var blendOutName = $"v4_{chain.SafeStem}_vb2_u32.buf";
            File.WriteAllBytes(Path.Combine(outMeshesDir, posOutName), meg.Vfs.ReadBytes(chain.BasePositionVfsPath));
            File.WriteAllBytes(Path.Combine(outMeshesDir, blendOutName), meg.Vfs.ReadBytes(chain.BaseBlendVfsPath));

            extraBlocks.AppendLine($"[{chain.Vb0U32BaseResourceName}]");
            extraBlocks.AppendLine("type = Buffer");
            extraBlocks.AppendLine("format = R32_UINT");
            extraBlocks.AppendLine($"filename = PortMeshes\\{posOutName}");
            extraBlocks.AppendLine();

            extraBlocks.AppendLine($"[{chain.Vb2U32BaseResourceName}]");
            extraBlocks.AppendLine("type = Buffer");
            extraBlocks.AppendLine("format = R32_UINT");
            extraBlocks.AppendLine($"filename = PortMeshes\\{blendOutName}");
            extraBlocks.AppendLine();

            extraBlocks.AppendLine($"[{chain.Vb0CurAliasName}]");
            extraBlocks.AppendLine();
            extraBlocks.AppendLine($"[{chain.Vb2CurAliasName}]");
            extraBlocks.AppendLine();

            // Emit optional U32 -> StructuredBuffer<Influence> (32B) bridge for vb2 modifications.
            string streamBlendInputRes = blendRes;
            string? u32ToBlendCsName = null;
            if (chain.ModifiesVb2)
            {
                const string bridgeFile = "generic_u32_to_blend32_dx12.cso";
                var srcBridge = Path.Combine(shadersDir, bridgeFile);
                if (File.Exists(srcBridge))
                {
                    File.Copy(srcBridge, Path.Combine(outShadersDir, bridgeFile), overwrite: true);
                }
                var blendStructRes = $"ResourceV4_{chain.SafeStem}_BlendStruct";
                u32ToBlendCsName = $"CustomShader_V4_{partId}_U32ToBlend32";
                var dispatch64 = (chain.VertexCount + 63) / 64;

                extraBlocks.AppendLine($"[{blendStructRes}]");
                extraBlocks.AppendLine("type = RWStructuredBuffer");
                extraBlocks.AppendLine("stride = 32");
                extraBlocks.AppendLine($"array = {chain.VertexCount}");
                extraBlocks.AppendLine("compute_scope = command_list");
                extraBlocks.AppendLine("compute_full_write = 1");
                extraBlocks.AppendLine();

                extraBlocks.AppendLine($"[{u32ToBlendCsName}]");
                extraBlocks.AppendLine($"cs = shaders\\{bridgeFile}");
                extraBlocks.AppendLine($"cs-t0 = {chain.Vb2CurAliasName}");
                extraBlocks.AppendLine($"cs-u0 = {blendStructRes}");
                extraBlocks.AppendLine($"dispatch = {dispatch64}, 1, 1");
                extraBlocks.AppendLine("cs-u0 = null");
                extraBlocks.AppendLine("cs-t0 = null");
                extraBlocks.AppendLine();

                streamBlendInputRes = blendStructRes;
            }

            // Emit working RWBuffer<uint> sections, sanitized SM6 shaders, and cloned PreSkin helper CommandLists.
            foreach (var wSec in chain.EmittedWorkBufferSections)
            {
                extraBlocks.AppendLine(FormatSingleSection(wSec));
            }
            foreach (var csSec in chain.EmittedShaderSections)
            {
                extraBlocks.AppendLine(FormatSingleSection(csSec));
                CollectReferencedSymbolsFromStatements(csSec.Statements, newlyReferencedCallables, newlyReferencedResources);
            }
            foreach (var hSec in chain.EmittedHelperCommandLists)
            {
                extraBlocks.AppendLine(FormatSingleSection(hSec));
                CollectReferencedSymbolsFromStatements(hSec.Statements, newlyReferencedCallables, newlyReferencedResources);
            }
            foreach (var req in chain.RequiredExtraResources)
            {
                newlyReferencedResources.Add(req);
            }

            // Replace `[CustomShader_<Part>_Skin]` with `_Stream` reading Vb0Cur + BlendStruct.
            var streamSkinSecName = $"{skinSecName}_Stream";
            var newSkinSecs = new StringBuilder();
            newSkinSecs.AppendLine($"[{streamSkinSecName}]");
            newSkinSecs.AppendLine($"cs = shaders\\{streamSkinShaderFile}");
            newSkinSecs.AppendLine($"cs-t0 = {chain.Vb0CurAliasName}");
            newSkinSecs.AppendLine($"cs-t1 = {streamBlendInputRes}");
            newSkinSecs.AppendLine($"cs-t2 = {paletteRes}");
            newSkinSecs.AppendLine($"cs-u0 = {skinnedOutRes}");
            newSkinSecs.AppendLine($"dispatch = {dispatchArgs}");
            newSkinSecs.AppendLine();
            iniText = skinSecRx.Replace(iniText, newSkinSecs.ToString(), 1);

            // Format driver statements and expand `__PB_PRESKIN_STREAM__` marker.
            var driverDoc = new IniDocumentNode("driver.ini", string.Empty, null, [],
                [new IniSectionNode("Tmp", IniSectionKind.CommandList, 0, 0, chain.PreSkinDriverStatements)], []);
            var driverLines = IniParser.FormatDocument(driverDoc)
                .Replace("\r\n", "\n")
                .Split('\n')
                .Skip(1)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .ToList();

            var expanded = new List<string>(driverLines.Count + 2);
            foreach (var line in driverLines)
            {
                var trimmed = line.Trim();
                if (trimmed.Equals("run = __PB_PRESKIN_STREAM__", StringComparison.OrdinalIgnoreCase))
                {
                    if (u32ToBlendCsName is not null)
                    {
                        expanded.Add($"run = {u32ToBlendCsName}");
                    }
                    expanded.Add($"run = {streamSkinSecName}");
                }
                else
                {
                    expanded.Add(trimmed);
                }
            }

            var preSkinCmdRx = new Regex(
                $@"^(\[{Regex.Escape(preSkinCmdName)}\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)",
                RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
            iniText = preSkinCmdRx.Replace(iniText, m =>
            {
                var body = m.Groups["body"].Value;
                var replacedBody = Regex.Replace(
                    body,
                    $@"^[ \t]*run[ \t]*=[ \t]*{Regex.Escape(skinSecName)}\b[^\r\n]*",
                    string.Join(Environment.NewLine, expanded),
                    RegexOptions.Multiline | RegexOptions.IgnoreCase);
                return m.Groups[1].Value + replacedBody;
            }, 1);
        }

        return iniText;
    }

    private static string ApplyHoistedOffscreenGraphicsBakes(
        string iniText,
        ModExecutionGraph meg,
        StringBuilder extraBlocks,
        HashSet<string> newlyReferencedCallables,
        HashSet<string> newlyReferencedResources)
    {
        var presentHooks = new List<string>();

        foreach (var plan in meg.HoistedOffscreenGraphicsBakes)
        {
            foreach (var r in plan.RenderTargetResources.Concat(plan.InputSrvResources))
            {
                newlyReferencedResources.Add(r);
            }

            foreach (var bSec in plan.EmittedBakeShaderSections)
            {
                extraBlocks.AppendLine(FormatSingleSection(bSec));
                CollectReferencedSymbolsFromStatements(bSec.Statements, newlyReferencedCallables, newlyReferencedResources);
            }

            var wrapperSec = new IniSectionNode(
                plan.TriggerCommandListName,
                IniSectionKind.CommandList,
                0,
                0,
                plan.SanitizedCommandListStatements);
            extraBlocks.AppendLine(FormatSingleSection(wrapperSec));
            CollectReferencedSymbolsFromStatements(plan.SanitizedCommandListStatements, newlyReferencedCallables, newlyReferencedResources);

            var guard = string.IsNullOrWhiteSpace(plan.GuardConditionExpr)
                ? "$pb_active > 0"
                : $"$pb_active > 0 && ({plan.GuardConditionExpr})";
            presentHooks.Add($"if {guard}");
            presentHooks.Add($"    run = {plan.TriggerCommandListName}");
            presentHooks.Add("endif");
        }

        if (presentHooks.Count == 0)
        {
            return iniText;
        }

        var hookBlock = string.Join(Environment.NewLine, presentHooks) + Environment.NewLine;
        var presentRx = new Regex(
            @"^(\[Present\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)",
            RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (presentRx.IsMatch(iniText))
        {
            return presentRx.Replace(iniText, m =>
                m.Groups[1].Value + m.Groups["body"].Value.TrimEnd() + Environment.NewLine + hookBlock + Environment.NewLine, 1);
        }

        return iniText.TrimEnd() + Environment.NewLine + Environment.NewLine + "[Present]" + Environment.NewLine + "post $pb_active = 0" + Environment.NewLine + hookBlock;
    }

    private static string ApplyHoistedComputeTextureBakes(
        string iniText,
        ModExecutionGraph meg,
        StringBuilder extraBlocks,
        HashSet<string> newlyReferencedCallables,
        HashSet<string> newlyReferencedResources)
    {
        var emittedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var preSkinHooks = new List<string>();

        foreach (var plan in meg.HoistedComputeTextureBakes)
        {
            if (!string.IsNullOrWhiteSpace(plan.CapturedSourceAliasResource))
            {
                extraBlocks.AppendLine($"[{plan.CapturedSourceAliasResource}]");
                extraBlocks.AppendLine();
            }

            foreach (var bSec in plan.EmittedBakeShaderSections)
            {
                if (emittedShaders.Add(bSec.Name))
                {
                    extraBlocks.AppendLine(FormatSingleSection(bSec));
                    CollectReferencedSymbolsFromStatements(bSec.Statements, newlyReferencedCallables, newlyReferencedResources);
                }
            }

            var hoistedSec = new IniSectionNode(
                plan.HoistedCommandListName,
                IniSectionKind.CommandList,
                0,
                0,
                plan.HoistedCommandListStatements);
            extraBlocks.AppendLine(FormatSingleSection(hoistedSec));
            CollectReferencedSymbolsFromStatements(plan.HoistedCommandListStatements, newlyReferencedCallables, newlyReferencedResources);
            preSkinHooks.Add($"run = {plan.HoistedCommandListName}");
        }

        if (preSkinHooks.Count == 0)
        {
            return iniText;
        }

        var hookBlock = string.Join(Environment.NewLine, preSkinHooks) + Environment.NewLine;
        var preSkinCmdRx = new Regex(
            @"^(\[CommandList_PreSkin_[^\]]+\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)",
            RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (preSkinCmdRx.IsMatch(iniText))
        {
            return preSkinCmdRx.Replace(iniText, m =>
                m.Groups[1].Value + m.Groups["body"].Value.TrimEnd() + Environment.NewLine + hookBlock + Environment.NewLine, 1);
        }

        return iniText;
    }

    private static void EmitMissingReachableCommandLists(
        ModExecutionGraph meg,
        HashSet<string> definedSections,
        HashSet<string> seedCallables,
        HashSet<string> newlyReferencedResources,
        StringBuilder extraBlocks)
    {
        var queue = new Queue<string>(seedCallables);
        var visited = new HashSet<string>(definedSections, StringComparer.OrdinalIgnoreCase);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!visited.Add(cur)) continue;

            var found = meg.FindSection(cur);
            if (found is null || found.Value.Section.Kind != IniSectionKind.CommandList)
            {
                continue;
            }

            extraBlocks.AppendLine(FormatSingleSection(found.Value.Section));
            var childCallables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectReferencedSymbolsFromStatements(found.Value.Section.Statements, childCallables, newlyReferencedResources);
            foreach (var child in childCallables)
            {
                if (!visited.Contains(child))
                {
                    queue.Enqueue(child);
                }
            }
        }
    }

    private static void EmitMissingResources(
        ModExecutionGraph meg,
        HashSet<string> definedSections,
        HashSet<string> neededResources,
        string outMeshesDir,
        string outTexDir,
        StringBuilder extraBlocks)
    {
        var copiedAssets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string CopyVfsAsset(string vfsPath, bool isMeshOrBuffer)
        {
            if (copiedAssets.TryGetValue(vfsPath, out var existing))
            {
                return existing;
            }

            var subFolder = isMeshOrBuffer ? "PortMeshes" : "PortTextures";
            var outDir = isMeshOrBuffer ? outMeshesDir : outTexDir;
            var safeName = Dx11IniSyntax.SanitizeFileName(Path.GetFileName(vfsPath.Replace('/', Path.DirectorySeparatorChar)));
            var candidate = Path.Combine(outDir, safeName);
            if (File.Exists(candidate))
            {
                // Re-use if exact same byte length, otherwise disambiguate with short path hash.
                var vfsBytes = meg.Vfs.ReadBytes(vfsPath);
                if (new FileInfo(candidate).Length != vfsBytes.LongLength)
                {
                    var stem = Path.GetFileNameWithoutExtension(safeName);
                    var ext = Path.GetExtension(safeName);
                    var shortHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(vfsPath)))[..6].ToLowerInvariant();
                    safeName = $"{stem}_{shortHash}{ext}";
                    candidate = Path.Combine(outDir, safeName);
                    File.WriteAllBytes(candidate, vfsBytes);
                }
            }
            else
            {
                File.WriteAllBytes(candidate, meg.Vfs.ReadBytes(vfsPath));
            }

            var rel = $@"{subFolder}\{safeName}";
            copiedAssets[vfsPath] = rel;
            return rel;
        }

        foreach (var resName in neededResources.OrderBy(r => r, StringComparer.OrdinalIgnoreCase))
        {
            if (definedSections.Contains(resName)
                || resName.StartsWith(@"Resource\", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!meg.Resources.TryGetValue(resName, out var rNode))
            {
                continue;
            }

            if (rNode.Section.RawPayloadBody is not null)
            {
                extraBlocks.AppendLine(FormatSingleSection(rNode.Section));
                definedSections.Add(resName);
                continue;
            }

            var hasFilename = rNode.Properties.ContainsKey("filename");
            if (hasFilename && rNode.ResolvedVfsPath is null)
            {
                continue; // Omit missing-file resources so PortIniValidator doesn't fail on broken author refs.
            }

            var isBuffer = (rNode.Properties.TryGetValue("type", out var tVal)
                            && tVal.Contains("Buffer", StringComparison.OrdinalIgnoreCase))
                           || (rNode.ResolvedVfsPath?.EndsWith(".buf", StringComparison.OrdinalIgnoreCase) == true)
                           || (rNode.ResolvedVfsPath?.EndsWith(".ib", StringComparison.OrdinalIgnoreCase) == true);

            var rebuiltStmts = new List<IniStmtNode>();
            foreach (var st in rNode.Section.Statements)
            {
                if (st is IniAssignmentStmt a && a.LeftTarget.Equals("filename", StringComparison.OrdinalIgnoreCase) && rNode.ResolvedVfsPath is not null)
                {
                    var copiedRel = CopyVfsAsset(rNode.ResolvedVfsPath, isBuffer);
                    rebuiltStmts.Add(new IniAssignmentStmt(a.LineNumber, IniStmtPhase.Normal, "filename", copiedRel, CleanTargetExpr: copiedRel));
                }
                else
                {
                    rebuiltStmts.Add(st);
                }
            }

            extraBlocks.AppendLine(FormatSingleSection(rNode.Section with { Statements = rebuiltStmts }));
            definedSections.Add(resName);
        }
    }

    internal static string UpgradeInstalledIniWithSkinActiveGuard(string iniText)
    {
        var guarded = ApplySkinActiveGuardToPureTex(iniText);
        if (ReferenceEquals(guarded, iniText) || string.Equals(guarded, iniText, StringComparison.Ordinal))
        {
            return iniText;
        }
        return EnsurePbActiveAndDeclaredGlobals(guarded);
    }

    internal static string ApplySkinActiveGuardToPureTex(string iniText)
    {
        var preSkinCmdRx = new Regex(
            @"^(\[CommandList_PreSkin_[^\]]+\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)",
            RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var pureTexSecRx = new Regex(
            @"^(\[TextureOverride_[^\]]*PureTex\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)",
            RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);

        if (!preSkinCmdRx.IsMatch(iniText) || !pureTexSecRx.IsMatch(iniText))
        {
            return iniText;
        }

        var nl = iniText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var guardedAny = false;

        var headerDirectiveRx = new Regex(
            @"^[ \t]*(?:hash|allow_duplicate_hash|match_[a-z0-9_]+|filter_index)[ \t]*=",
            RegexOptions.IgnoreCase);

        var work = pureTexSecRx.Replace(iniText, m =>
        {
            var header = m.Groups[1].Value;
            var body = m.Groups["body"].Value;
            if (Regex.IsMatch(body, @"^[ \t]*if[ \t]+\$pb_skin_active\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                return m.Value;
            }

            var headerLines = new List<string>();
            var execLines = new List<string>();
            var hasAllowDup = false;
            var pastHeaders = false;

            foreach (var rawLine in body.Split(["\r\n", "\n"], StringSplitOptions.None))
            {
                var trimmed = rawLine.Trim();
                if (!pastHeaders && trimmed.Length == 0)
                {
                    continue;
                }
                if (!pastHeaders && headerDirectiveRx.IsMatch(rawLine))
                {
                    if (trimmed.StartsWith("allow_duplicate_hash", StringComparison.OrdinalIgnoreCase))
                    {
                        hasAllowDup = true;
                    }
                    headerLines.Add(rawLine);
                    continue;
                }
                pastHeaders = true;
                execLines.Add(rawLine);
            }

            while (execLines.Count > 0 && string.IsNullOrWhiteSpace(execLines[^1]))
            {
                execLines.RemoveAt(execLines.Count - 1);
            }

            if (execLines.Count == 0)
            {
                return m.Value;
            }

            if (!hasAllowDup)
            {
                // Insert right after `hash = ...` so runtime suppresses duplicate-hash warnings across coexisting skins.
                var hashIdx = headerLines.FindIndex(l => l.TrimStart().StartsWith("hash", StringComparison.OrdinalIgnoreCase));
                headerLines.Insert(hashIdx >= 0 ? hashIdx + 1 : 0, "allow_duplicate_hash = true");
            }

            var sb = new StringBuilder();
            sb.Append(header);
            foreach (var hl in headerLines)
            {
                sb.Append(hl).Append(nl);
            }
            sb.Append("if $pb_skin_active == 1").Append(nl);
            foreach (var el in execLines)
            {
                if (string.IsNullOrWhiteSpace(el))
                {
                    sb.Append(nl);
                }
                else
                {
                    sb.Append("    ").Append(el).Append(nl);
                }
            }
            sb.Append("endif").Append(nl).Append(nl);
            guardedAny = true;
            return sb.ToString();
        });

        if (!guardedAny)
        {
            return iniText;
        }

        // Set `$pb_skin_active = 1` in every skin-specific `[CommandList_PreSkin_*]` and non-PureTex `[TextureOverride_*Draw]`.
        work = preSkinCmdRx.Replace(work, m =>
        {
            var body = m.Groups["body"].Value;
            if (Regex.IsMatch(body, @"^[ \t]*\$pb_skin_active[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                return m.Value;
            }
            return m.Groups[1].Value + "$pb_skin_active = 1" + nl + body;
        });

        var drawSecRx = new Regex(
            @"^(\[TextureOverride_[^\]]*Draw\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)",
            RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        work = drawSecRx.Replace(work, m =>
        {
            var body = m.Groups["body"].Value;
            if (Regex.IsMatch(body, @"^[ \t]*\$pb_skin_active[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                return m.Value;
            }
            var lines = body.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();
            var insertAt = 0;
            while (insertAt < lines.Count && (string.IsNullOrWhiteSpace(lines[insertAt]) || headerDirectiveRx.IsMatch(lines[insertAt])))
            {
                insertAt++;
            }
            lines.Insert(insertAt, "$pb_skin_active = 1");
            return m.Groups[1].Value + string.Join(nl, lines);
        });

        // Ensure `post $pb_skin_active = 0` in `[Present]` (creating `[Present]` if absent).
        var presentRx = new Regex(@"^(\[Present\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (presentRx.IsMatch(work))
        {
            work = presentRx.Replace(work, m =>
            {
                var body = m.Groups["body"].Value;
                if (Regex.IsMatch(body, @"^[ \t]*post[ \t]+\$pb_skin_active[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    return m.Value;
                }
                return m.Groups[1].Value + "post $pb_skin_active = 0" + nl + body;
            }, 1);
        }
        else
        {
            var constRx = new Regex(@"^(\[Constants\][ \t]*\r?\n.*?)(?=^\[|\z)", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (constRx.IsMatch(work))
            {
                work = constRx.Replace(work, m =>
                    m.Value.TrimEnd() + nl + nl + "[Present]" + nl + "post $pb_skin_active = 0" + nl + nl, 1);
            }
            else
            {
                work = "[Present]" + nl + "post $pb_skin_active = 0" + nl + nl + work;
            }
        }

        return work;
    }

    private static string EnsurePbActiveAndDeclaredGlobals(string iniText)
    {
        var work = iniText;

        if (work.Contains("$pb_active", StringComparison.OrdinalIgnoreCase))
        {
            // Ensure `post $pb_active = 0` in `[Present]` and `$pb_active = 1` in `[CommandList_PreSkin_*]` / `[TextureOverride_*]`.
            var presentRx = new Regex(@"^(\[Present\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (presentRx.IsMatch(work))
            {
                work = presentRx.Replace(work, m =>
                {
                    var body = m.Groups["body"].Value;
                    if (Regex.IsMatch(body, @"^[ \t]*post[ \t]+\$pb_active[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    {
                        return m.Value;
                    }
                    return m.Groups[1].Value + "post $pb_active = 0" + Environment.NewLine + body;
                }, 1);
            }

            var preSkinRx = new Regex(@"^(\[CommandList_PreSkin_[^\]]+\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
            work = preSkinRx.Replace(work, m =>
            {
                var body = m.Groups["body"].Value;
                if (Regex.IsMatch(body, @"^[ \t]*\$pb_active[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    return m.Value;
                }
                return m.Groups[1].Value + "$pb_active = 1" + Environment.NewLine + body;
            });
        }

        // Synthesize any undeclared local `$var` into `[Constants]`.
        var declaredGlobals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var constRx = new Regex(@"^(\[Constants\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var constMatch = constRx.Match(work);
        if (constMatch.Success)
        {
            foreach (Match gm in Regex.Matches(constMatch.Groups["body"].Value, @"^[ \t]*global(?:\s+persist)?(?:\s+export)?\s+(\$[A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                declaredGlobals.Add(gm.Groups[1].Value);
            }
        }

        var missingGlobals = new List<string>();
        foreach (var (sName, sBody) in Dx11IniSyntax.ParseSections(work))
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
            foreach (Match vm in Regex.Matches(stripped, @"(?<![\\A-Za-z0-9_.])\$[A-Za-z_][A-Za-z0-9_]*"))
            {
                var v = vm.Value;
                if (!locals.Contains(v) && declaredGlobals.Add(v))
                {
                    missingGlobals.Add($"global {v} = 0");
                }
            }
        }

        if (missingGlobals.Count > 0)
        {
            if (constMatch.Success)
            {
                work = constRx.Replace(work, m =>
                    m.Groups[1].Value + m.Groups["body"].Value.TrimEnd() + Environment.NewLine + string.Join(Environment.NewLine, missingGlobals) + Environment.NewLine + Environment.NewLine, 1);
            }
            else
            {
                work = "[Constants]" + Environment.NewLine + string.Join(Environment.NewLine, missingGlobals) + Environment.NewLine + Environment.NewLine + work;
            }
        }

        return work;
    }

    private static string FormatSingleSection(IniSectionNode section)
    {
        var tmpDoc = new IniDocumentNode("sec.ini", string.Empty, null, [], [section], []);
        return IniParser.FormatDocument(tmpDoc).TrimEnd() + Environment.NewLine;
    }

    private static HashSet<string> CollectDefinedSections(string iniText)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, _) in Dx11IniSyntax.ParseSections(iniText))
        {
            set.Add(name.Trim());
        }
        return set;
    }

    private static readonly Regex LocalResourceTokenRegex = new(
        @"(?<![A-Za-z0-9_\\])(Resource[A-Za-z0-9_]+)(?![A-Za-z0-9_\\])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static void CollectReferencedSymbolsFromStatements(
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> callables,
        HashSet<string> resources)
    {
        void AddResourcesFromText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (Match m in LocalResourceTokenRegex.Matches(text))
            {
                resources.Add(m.Groups[1].Value);
            }
        }

        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniRunStmt r:
                    callables.Add(r.TargetSection.Trim());
                    break;
                case IniAssignmentStmt a:
                {
                    var lhs = a.LeftTarget.Trim();
                    if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && !lhs.StartsWith(@"Resource\", StringComparison.OrdinalIgnoreCase))
                    {
                        resources.Add(lhs);
                    }
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && !rhs.StartsWith(@"Resource\", StringComparison.OrdinalIgnoreCase))
                    {
                        resources.Add(rhs);
                    }
                    else
                    {
                        AddResourcesFromText(a.RightRawValue);
                    }
                    break;
                }
                case IniVarDeclStmt v:
                    AddResourcesFromText(v.InitialValueExpr);
                    break;
                case IniIfChainStmt ic:
                    foreach (var br in ic.Branches)
                    {
                        AddResourcesFromText(br.ConditionRaw);
                        CollectReferencedSymbolsFromStatements(br.Body, callables, resources);
                    }
                    break;
            }
        }
    }

    private static string EnsureCbvPatchUavComputeScope(
        string iniText,
        IReadOnlyList<IniSectionNode> cbvPatchSections)
    {
        var uavResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sec in cbvPatchSections)
        {
            foreach (var stmt in EnumerateAllStatements(sec.Statements))
            {
                if (stmt is IniAssignmentStmt a
                    && Regex.IsMatch(a.LeftTarget.Trim(), @"^cs-u\d+$", RegexOptions.IgnoreCase))
                {
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        uavResources.Add(rhs);
                    }
                }
            }
        }

        if (uavResources.Count == 0)
        {
            return iniText;
        }

        foreach (var resName in uavResources)
        {
            var pattern = $@"(?ms)(^\[{Regex.Escape(resName)}\][ \t]*\r?\n)(?<body>.*?)(?=^\[|\z)";
            iniText = Regex.Replace(
                iniText,
                pattern,
                m =>
                {
                    var header = m.Groups[1].Value;
                    var body = m.Groups["body"].Value;
                    var originalBody = body;

                    // DX12 Constant Buffer Views require a 256-byte aligned size; pad CBV patch RWBuffer array counts up to a 256B boundary.
                    var elemBytes = TryResolveBufferElementByteSize(body);
                    if (elemBytes > 0 && (256 % elemBytes) == 0)
                    {
                        var alignElems = 256 / elemBytes;
                        body = Regex.Replace(
                            body,
                            @"(^[ \t]*array[ \t]*=[ \t]*)(\d+)([ \t]*\r?$)",
                            am =>
                            {
                                if (!int.TryParse(am.Groups[2].Value, out var count) || count <= 0)
                                {
                                    return am.Value;
                                }
                                var alignedCount = ((count + alignElems - 1) / alignElems) * alignElems;
                                return alignedCount != count
                                    ? am.Groups[1].Value + alignedCount + am.Groups[3].Value
                                    : am.Value;
                            },
                            RegexOptions.Multiline | RegexOptions.IgnoreCase);
                    }

                    var additions = new StringBuilder();
                    if (!Regex.IsMatch(body, @"^[ \t]*compute_scope[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    {
                        additions.AppendLine("compute_scope = command_list");
                    }
                    if (!Regex.IsMatch(body, @"^[ \t]*compute_full_write[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    {
                        additions.AppendLine("compute_full_write = 1");
                    }
                    if (additions.Length == 0 && body == originalBody)
                    {
                        return m.Value;
                    }
                    if (additions.Length == 0)
                    {
                        return header + body;
                    }
                    var trimmedBody = body.TrimEnd('\r', '\n');
                    var trailing = body[trimmedBody.Length..];
                    if (string.IsNullOrEmpty(trailing))
                    {
                        trailing = Environment.NewLine;
                    }
                    return header
                        + (trimmedBody.Length > 0 ? trimmedBody + Environment.NewLine : string.Empty)
                        + additions.ToString().TrimEnd('\r', '\n')
                        + trailing;
                },
                RegexOptions.IgnoreCase);
        }

        return iniText;
    }

    private static int TryResolveBufferElementByteSize(string resourceBody)
    {
        var strideMatch = Regex.Match(resourceBody, @"^[ \t]*stride[ \t]*=[ \t]*(\d+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (strideMatch.Success && int.TryParse(strideMatch.Groups[1].Value, out var stride) && stride > 0)
        {
            return stride;
        }

        var fmtMatch = Regex.Match(resourceBody, @"^[ \t]*format[ \t]*=[ \t]*([A-Za-z0-9_]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (!fmtMatch.Success)
        {
            return 0;
        }

        var fmt = fmtMatch.Groups[1].Value.ToUpperInvariant();
        if (fmt.StartsWith("DXGI_FORMAT_", StringComparison.Ordinal))
        {
            fmt = fmt["DXGI_FORMAT_".Length..];
        }

        if (fmt.StartsWith("R32G32B32A32_", StringComparison.Ordinal)) return 16;
        if (fmt.StartsWith("R32G32B32_", StringComparison.Ordinal)) return 12;
        if (fmt.StartsWith("R32G32_", StringComparison.Ordinal) || fmt.StartsWith("R16G16B16A16_", StringComparison.Ordinal)) return 8;
        if (fmt.StartsWith("R32_", StringComparison.Ordinal) || fmt.StartsWith("R16G16_", StringComparison.Ordinal) || fmt.StartsWith("R8G8B8A8_", StringComparison.Ordinal) || fmt.StartsWith("B8G8R8A8_", StringComparison.Ordinal)) return 4;
        if (fmt.StartsWith("R16_", StringComparison.Ordinal) || fmt.StartsWith("R8G8_", StringComparison.Ordinal)) return 2;
        if (fmt.StartsWith("R8_", StringComparison.Ordinal)) return 1;
        return 0;
    }

    private static IEnumerable<IniStmtNode> EnumerateAllStatements(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            yield return s;
            if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    foreach (var child in EnumerateAllStatements(br.Body))
                    {
                        yield return child;
                    }
                }
            }
        }
    }

    private static Dictionary<string, int> ComputeMergedBoneCeilingsByDx12IbHash(
        ModExecutionGraph meg,
        Dx11MatchedModIr analysis)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (meg.MultiPartSkeletonAssemblyChains.Count == 0)
        {
            return result;
        }

        foreach (var chain in meg.MultiPartSkeletonAssemblyChains)
        {
            var matchedParts = new List<CharacterPartProfile>();
            var allMatched = true;
            foreach (var src in chain.CaptureSources)
            {
                var mp = analysis.MatchedDraws
                    .FirstOrDefault(m => m.VbGroup is not null
                                         && m.Part?.PreSkin?.BoneCount > 0
                                         && m.VbGroup.Dx11Hash.Equals(src.VbDx11Hash, StringComparison.OrdinalIgnoreCase))
                    .Part;
                if (mp is null)
                {
                    allMatched = false;
                    break;
                }
                matchedParts.Add(mp);
            }

            if (!allMatched || matchedParts.Count < 2)
            {
                continue;
            }

            var totalBones = matchedParts
                .GroupBy(p => p.Dx12IbHash, StringComparer.OrdinalIgnoreCase)
                .Sum(g => g.First().PreSkin!.BoneCount!.Value);

            foreach (var mp in matchedParts)
            {
                if (!result.TryGetValue(mp.Dx12IbHash, out var prev) || totalBones > prev)
                {
                    result[mp.Dx12IbHash] = totalBones;
                }
            }
        }

        return result;
    }

    private static string ApplyMultiPartSkeletonAssemblyChains(
        string iniText,
        ModExecutionGraph meg,
        Dx11MatchedModIr analysis,
        string shadersDir,
        string outShadersDir,
        StringBuilder extraBlocks)
    {
        foreach (var helperCso in new[]
                 {
                     "generic_dx12_palette_to_dx11_bones.cso",
                     "generic_dx11_bones_to_dx12_palette.cso"
                 })
        {
            var src = Path.Combine(shadersDir, helperCso);
            if (File.Exists(src))
            {
                File.Copy(src, Path.Combine(outShadersDir, helperCso), overwrite: true);
            }
        }

        foreach (var chain in meg.MultiPartSkeletonAssemblyChains)
        {
            var cid = chain.ChainId;
            var resolvedSources = new List<(V4SkeletonCaptureSource Source, CharacterPartProfile Part, string PaletteRes)>();
            var allSourcesOk = true;

            foreach (var src in chain.CaptureSources)
            {
                var part = analysis.MatchedDraws
                    .FirstOrDefault(m => m.VbGroup is not null
                                         && m.Part?.PreSkin?.BoneCount > 0
                                         && m.VbGroup.Dx11Hash.Equals(src.VbDx11Hash, StringComparison.OrdinalIgnoreCase))
                    .Part;
                if (part is null)
                {
                    allSourcesOk = false;
                    break;
                }

                var skinSecName = $"CustomShader_{part.PartId}_Skin";
                var skinSecRx = new Regex(
                    $@"^\[{Regex.Escape(skinSecName)}(?:_v\d+)?\][ \t]*\r?\n(?<body>.*?)(?=^\[|\z)",
                    RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
                var skinMatch = skinSecRx.Match(iniText);
                if (!skinMatch.Success)
                {
                    allSourcesOk = false;
                    break;
                }

                var skinKv = Dx11IniSyntax.ParseAssignments(skinMatch.Groups["body"].Value);
                if (!skinKv.TryGetValue("cs-t2", out var paletteRes) || string.IsNullOrWhiteSpace(paletteRes))
                {
                    allSourcesOk = false;
                    break;
                }

                resolvedSources.Add((src, part, paletteRes.Trim()));
            }

            if (!allSourcesOk || resolvedSources.Count < 2)
            {
                continue;
            }

            // Resolve all target parts that consume the merged skeleton palette.
            var targetPartIds = new List<string>();
            var seenTargetParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tgt in chain.LbsTargets)
            {
                var part = analysis.MatchedDraws
                    .FirstOrDefault(m => m.VbGroup is not null
                                         && m.Part?.PreSkin is not null
                                         && m.VbGroup.Dx11Hash.Equals(tgt.VbDx11Hash, StringComparison.OrdinalIgnoreCase))
                    .Part;
                if (part is not null && seenTargetParts.Add(part.PartId))
                {
                    targetPartIds.Add(part.PartId);
                }
            }

            if (targetPartIds.Count == 0)
            {
                continue;
            }

            var totalMergedBones = resolvedSources.Sum(s => s.Part.PreSkin!.BoneCount!.Value);
            var mergedFloat4Count = totalMergedBones * 3;
            var assembleDispatchX = chain.MergedBoneDispatchX > 0
                ? chain.MergedBoneDispatchX
                : (mergedFloat4Count + 63) / 64;
            var toDx12DispatchX = (totalMergedBones + 63) / 64;

            var mergedDx11Res = $"Resource_V4_{cid}_MergedDx11Bones";
            var mergedDx12Res = $"Resource_V4_{cid}_MergedDx12Palette";
            var assembleSec = $"CustomShader_V4_{cid}_Assemble";
            var toDx12Sec = $"CustomShader_V4_{cid}_Dx11ToDx12";
            var barrierCmd = $"CommandList_V4_SkelBarrier_{cid}";

            // 1. Emit per-source persistent DX11 bone buffers + Dx12ToDx11 conversion shaders.
            for (var i = 0; i < resolvedSources.Count; i++)
            {
                var (_, part, paletteRes) = resolvedSources[i];
                var liveBones = part.PreSkin!.BoneCount!.Value;
                var f4Count = liveBones * 3;
                var dx12ToDx11Dispatch = (liveBones + 63) / 64;
                var bonesRes = $"Resource_V4_{cid}_Dx11Bones_{i}";
                var scratchRes = $"Resource_V4_{cid}_Dx11BonesScratch_{i}";
                var convSec = $"CustomShader_V4_{cid}_Dx12ToDx11_{i}";

                extraBlocks.AppendLine($"[{bonesRes}]");
                extraBlocks.AppendLine("type = RWBuffer");
                extraBlocks.AppendLine("format = DXGI_FORMAT_R32G32B32A32_FLOAT");
                extraBlocks.AppendLine($"array = {f4Count}");
                extraBlocks.AppendLine("compute_full_write = 1");
                extraBlocks.AppendLine();

                extraBlocks.AppendLine($"[{scratchRes}]");
                extraBlocks.AppendLine("type = RWBuffer");
                extraBlocks.AppendLine("format = DXGI_FORMAT_R32G32B32A32_FLOAT");
                extraBlocks.AppendLine($"array = {f4Count}");
                extraBlocks.AppendLine("compute_scope = command_list");
                extraBlocks.AppendLine("compute_full_write = 1");
                extraBlocks.AppendLine();

                extraBlocks.AppendLine($"[{convSec}]");
                extraBlocks.AppendLine("cs = shaders\\generic_dx12_palette_to_dx11_bones.cso");
                extraBlocks.AppendLine($"cs-t0 = {paletteRes}");
                extraBlocks.AppendLine($"cs-u0 = {bonesRes}");
                extraBlocks.AppendLine($"cs-u1 = {scratchRes}");
                extraBlocks.AppendLine($"dispatch = {dx12ToDx11Dispatch}, 1, 1");
                extraBlocks.AppendLine();
            }

            // 2. Emit merged DX11 bone buffer, Mod's SM6 BonePaletteAssembleCompute CS, and Dx11ToDx12Palette CS.
            extraBlocks.AppendLine($"[{mergedDx11Res}]");
            extraBlocks.AppendLine("type = RWBuffer");
            extraBlocks.AppendLine("format = DXGI_FORMAT_R32G32B32A32_FLOAT");
            extraBlocks.AppendLine($"array = {mergedFloat4Count}");
            extraBlocks.AppendLine("compute_full_write = 1");
            extraBlocks.AppendLine();

            extraBlocks.AppendLine($"[{assembleSec}]");
            extraBlocks.AppendLine($"cs = {chain.CompiledAssembleCsRelPath}");
            for (var i = 0; i < resolvedSources.Count; i++)
            {
                extraBlocks.AppendLine($"cs-t{resolvedSources[i].Source.AssembleInputSlot} = Resource_V4_{cid}_Dx11Bones_{i}");
            }
            extraBlocks.AppendLine($"cs-u0 = {mergedDx11Res}");
            extraBlocks.AppendLine($"dispatch = {assembleDispatchX}, 1, 1");
            extraBlocks.AppendLine();

            extraBlocks.AppendLine($"[{mergedDx12Res}]");
            extraBlocks.AppendLine("type = RWStructuredBuffer");
            extraBlocks.AppendLine("stride = 64");
            extraBlocks.AppendLine($"array = {totalMergedBones}");
            extraBlocks.AppendLine("compute_full_write = 1");
            extraBlocks.AppendLine();

            extraBlocks.AppendLine($"[{toDx12Sec}]");
            extraBlocks.AppendLine("cs = shaders\\generic_dx11_bones_to_dx12_palette.cso");
            extraBlocks.AppendLine($"cs-t0 = {mergedDx11Res}");
            extraBlocks.AppendLine($"cs-u0 = {mergedDx12Res}");
            extraBlocks.AppendLine($"dispatch = {toDx12DispatchX}, 1, 1");
            extraBlocks.AppendLine();

            // 3. Rewire every target part's `[CustomShader_<Part>_Skin*]` to read `mergedDx12Res` on `cs-t2`,
            //    and collect all target skin shader names to dispatch inside the shared barrier.
            var targetSkinRuns = new List<string>();
            foreach (var targetPartId in targetPartIds)
            {
                var partSkinRx = new Regex(
                    $@"^(\[CustomShader_{Regex.Escape(targetPartId)}(?:_v\d+)?_Skin\])[ \t]*\r?\n(?<body>.*?)(?=^\[|\z)",
                    RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
                iniText = partSkinRx.Replace(iniText, m =>
                {
                    var header = m.Groups[1].Value;
                    var secName = header.Trim('[', ']');
                    if (!targetSkinRuns.Contains(secName, StringComparer.OrdinalIgnoreCase))
                    {
                        targetSkinRuns.Add(secName);
                    }
                    var body = Regex.Replace(
                        m.Groups["body"].Value,
                        @"^([ \t]*cs-t2[ \t]*=[ \t]*).*$",
                        $"$1{mergedDx12Res}",
                        RegexOptions.Multiline | RegexOptions.IgnoreCase);
                    return $"{header}\r\n{body}";
                });
            }

            if (targetSkinRuns.Count == 0)
            {
                continue;
            }

            // 4. Emit shared barrier CommandList with first-frame full-barrier + subsequent-frame frustum-cull resilience.
            var allCapCond = string.Join(" && ", Enumerable.Range(0, resolvedSources.Count).Select(i => $"$v4_{cid}_cap_{i} == 1"));
            extraBlocks.AppendLine($"[{barrierCmd}]");
            extraBlocks.AppendLine($"if $v4_{cid}_done == 0 && {allCapCond}");
            extraBlocks.AppendLine($"    $v4_{cid}_ever_ready = 1");
            extraBlocks.AppendLine($"    run = {assembleSec}");
            extraBlocks.AppendLine($"    run = {toDx12Sec}");
            foreach (var skinSec in targetSkinRuns)
            {
                extraBlocks.AppendLine($"    run = {skinSec}");
            }
            extraBlocks.AppendLine($"    $v4_{cid}_done = 1");
            extraBlocks.AppendLine($"elif $v4_{cid}_ever_ready == 1 && $v4_{cid}_done == 0");
            extraBlocks.AppendLine($"    run = {assembleSec}");
            extraBlocks.AppendLine($"    run = {toDx12Sec}");
            foreach (var skinSec in targetSkinRuns)
            {
                extraBlocks.AppendLine($"    run = {skinSec}");
            }
            extraBlocks.AppendLine("endif");
            extraBlocks.AppendLine();

            // 5. Rewire each source part's `[CommandList_PreSkin_<Part>]` to capture into Dx11Bones_i and invoke the barrier.
            for (var i = 0; i < resolvedSources.Count; i++)
            {
                var partId = resolvedSources[i].Part.PartId;
                var preSkinCmd = $"CommandList_PreSkin_{partId}";
                var preSkinRx = new Regex(
                    $@"^(\[{Regex.Escape(preSkinCmd)}\])[ \t]*\r?\n(?<body>.*?)(?=^\[|\z)",
                    RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
                var idx = i;
                iniText = preSkinRx.Replace(iniText, m =>
                {
                    var body = m.Groups["body"].Value;
                    // Remove direct local skin dispatch for parts now driven by the shared merged-skeleton barrier.
                    body = Regex.Replace(
                        body,
                        $@"^[ \t]*run[ \t]*=[ \t]*CustomShader_{Regex.Escape(partId)}(?:_v\d+)?_Skin[ \t]*\r?\n?",
                        string.Empty,
                        RegexOptions.Multiline | RegexOptions.IgnoreCase);
                    var trimmedBody = body.TrimEnd('\r', '\n');
                    var inject = new StringBuilder();
                    if (!string.IsNullOrEmpty(trimmedBody))
                    {
                        inject.AppendLine(trimmedBody);
                    }
                    inject.AppendLine($"run = CustomShader_V4_{cid}_Dx12ToDx11_{idx}");
                    inject.AppendLine($"$v4_{cid}_cap_{idx} = 1");
                    inject.AppendLine($"run = {barrierCmd}");
                    inject.AppendLine();
                    return $"{m.Groups[1].Value}\r\n{inject}";
                });
            }

            // 6. Inject barrier globals into [Constants] and frame-end `post` resets into [Present].
            var constLines = Enumerable.Range(0, resolvedSources.Count)
                .Select(i => $"global $v4_{cid}_cap_{i} = 0")
                .Concat([$"global $v4_{cid}_done = 0", $"global $v4_{cid}_ever_ready = 0"])
                .ToList();
            iniText = InjectLinesIntoIniSection(iniText, "Constants", constLines, prepend: false);

            var presentLines = Enumerable.Range(0, resolvedSources.Count)
                .Select(i => $"post $v4_{cid}_cap_{i} = 0")
                .Concat([$"post $v4_{cid}_done = 0"])
                .ToList();
            iniText = InjectLinesIntoIniSection(iniText, "Present", presentLines, prepend: false);
        }

        return iniText;
    }

    private static string InjectLinesIntoIniSection(
        string iniText,
        string sectionName,
        IReadOnlyList<string> linesToInject,
        bool prepend)
    {
        if (linesToInject.Count == 0)
        {
            return iniText;
        }

        var secRx = new Regex(
            $@"^(\[{Regex.Escape(sectionName)}\])[ \t]*\r?\n(?<body>.*?)(?=^\[|\z)",
            RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var match = secRx.Match(iniText);
        var block = string.Join(Environment.NewLine, linesToInject);
        if (match.Success)
        {
            var body = match.Groups["body"].Value.TrimEnd('\r', '\n');
            var newBody = prepend
                ? $"{block}{Environment.NewLine}{body}{Environment.NewLine}{Environment.NewLine}"
                : (string.IsNullOrEmpty(body)
                    ? $"{block}{Environment.NewLine}{Environment.NewLine}"
                    : $"{body}{Environment.NewLine}{block}{Environment.NewLine}{Environment.NewLine}");
            return iniText[..match.Index] + $"{match.Groups[1].Value}{Environment.NewLine}{newBody}" + iniText[(match.Index + match.Length)..];
        }

        return iniText.TrimEnd() + $"{Environment.NewLine}{Environment.NewLine}[{sectionName}]{Environment.NewLine}{block}{Environment.NewLine}";
    }
}
