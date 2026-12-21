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
        var built = V3ScheduleEmitter.EmitPackage(overlayVfs, analysis, pkgRoot, shadersDir, options);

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

        // 6. Emit any transitive helper CommandLists referenced by V4 PreSkin morph drivers or hoisted bakers.
        var definedSections = CollectDefinedSections(iniText + "\n" + extraInjectedBlocks);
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

        // 8. Ensure `$pb_active` lifecycle & any newly referenced `$global` variables are declared in `[Constants]` for strict validation.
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
            Diagnostics: meg.Diagnostics.Entries);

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
                    meg.ReplaceSectionStatements(sec.Name, cleaned);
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
            var matched = analysis.MatchedDraws.FirstOrDefault(m =>
                m.VbGroup is not null
                && m.VbGroup.Dx11Hash.Equals(vbHash, StringComparison.OrdinalIgnoreCase));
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

    private static void CollectReferencedSymbolsFromStatements(
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> callables,
        HashSet<string> resources)
    {
        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniRunStmt r:
                    callables.Add(r.TargetSection.Trim());
                    break;
                case IniAssignmentStmt a:
                {
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && !rhs.StartsWith(@"Resource\", StringComparison.OrdinalIgnoreCase))
                    {
                        resources.Add(rhs);
                    }
                    break;
                }
                case IniIfChainStmt ic:
                    foreach (var br in ic.Branches)
                    {
                        CollectReferencedSymbolsFromStatements(br.Body, callables, resources);
                    }
                    break;
            }
        }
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
}
