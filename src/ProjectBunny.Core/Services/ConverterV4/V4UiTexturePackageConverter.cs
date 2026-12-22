using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Graph;

namespace ProjectBunny.Core.Services.ConverterV4;

internal sealed record V4UiTexturePackPlan(
    AutoConvertPreflightReport Report,
    int StaticTextureOverrideCount,
    int DynamicTextureOverrideCount,
    int RemappedCharacterProbeCount,
    bool RequiresUiSpriteShaderRegex,
    IReadOnlyList<IniSectionNode> EmittedSections,
    IReadOnlyDictionary<string, (string VfsKey, string PackageRelativeWinPath)> ReferencedTextureFiles);

/// <summary>
/// Converter V4 dedicated compilation pipeline for DX11 2D UI &amp; pure texture replacement packs
/// (both Tier-1 pure static <c>this = Resource*</c> icon/sticker packs and Tier-2 character-presence-aware
/// dynamic UI packs such as character-themed menus, skill panels, and drive-disc overlays).
/// </summary>
internal static class V4UiTexturePackageConverter
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dds", ".png", ".jpg", ".jpeg", ".tga", ".bmp"
    };

    private static readonly HashSet<string> MeshExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".buf", ".ib", ".vb"
    };

    private static readonly Regex Hex8Regex = new(@"^[0-9a-f]{8}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VarTokenRegex = new(@"\$[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);
    private static readonly Regex SectionSpaceRegex = new(@"\s+", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static bool TryAnalyze(
        ModExecutionGraph meg,
        string sourcePath,
        IReadOnlyList<CharacterProfile> profiles,
        out V4UiTexturePackPlan? plan)
    {
        plan = null;
        if (!meg.HasActiveInis || meg.AnyDx12)
        {
            return false;
        }

        // 1. Disqualify 3D mesh / custom HLSL / DXBC ShaderRegex injection packages.
        if (meg.ClassifiedShaders.Count > 0 || meg.ShaderRegexIntents.Count > 0)
        {
            return false;
        }

        foreach (var res in meg.Resources.Values)
        {
            if (res.Properties.TryGetValue("filename", out var fn) && !string.IsNullOrWhiteSpace(fn))
            {
                var ext = Path.GetExtension(fn.Trim());
                if (MeshExtensions.Contains(ext))
                {
                    return false;
                }
            }
        }

        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.CustomShader)
                {
                    if (!IsHelpNotificationSection(sec))
                    {
                        return false;
                    }
                }
                else if (sec.Kind is IniSectionKind.TextureOverride or IniSectionKind.CommandList)
                {
                    if (Contains3dGeometryOrMultiSlotMaterialDirectives(sec.Statements))
                    {
                        return false;
                    }
                }
            }
        }

        // 2. Identify pruned help.ini CommandLists (e.g. CommandListCreditInfo) so calls to them are stripped cleanly.
        var prunedHelpCallables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.CommandList && IsOnlyHelpNotificationStatements(sec.Statements))
                {
                    prunedHelpCallables.Add(sec.Name);
                }
            }
        }

        // 3. Collect DX11 ShaderOverride state assignments (e.g. [ShaderOverride UI Hp bar VS] -> $combat = 3)
        //    so orphaned state variables can be migrated to combat UI texture probes.
        var prunedShaderOverrideAssignments = new List<(string SectionName, IniAssignmentStmt Assignment)>();
        var prunedShaderOverrideNames = new List<string>();
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind != IniSectionKind.ShaderOverride) continue;
                prunedShaderOverrideNames.Add(sec.Name);
                foreach (var st in sec.Statements)
                {
                    if (st is IniAssignmentStmt assign && assign.LeftTarget.StartsWith('$'))
                    {
                        prunedShaderOverrideAssignments.Add((sec.Name, assign));
                    }
                }
            }
        }

        // 4. Build DX11 3D character hash -> DX12 IB hash lookup for character-presence UI sensors.
        var dx11CharHashToDx12Ib = BuildDx11CharacterHashLookup(profiles);

        // 5. Inspect & normalize [TextureOverride*] sections.
        var rawTexOverrides = new List<(string SourceIni, IniSectionNode Section, string Hash, bool HasTextureSwap, bool WasRemapped3dProbe)>();
        var totalTextureSwaps = 0;

        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind != IniSectionKind.TextureOverride) continue;

                var cleanedStmts = SanitizeStatements(sec.Statements, meg, prunedHelpCallables, out var hasTexSwap);
                var hashVal = FindTopLevelHash(cleanedStmts);
                if (hashVal is null || !Hex8Regex.IsMatch(hashVal))
                {
                    continue;
                }

                var wasRemapped3dProbe = false;
                if (!hasTexSwap && dx11CharHashToDx12Ib.TryGetValue(hashVal, out var mapped3d))
                {
                    hashVal = mapped3d.Dx12IbHash.ToLowerInvariant();
                    cleanedStmts = ReplaceTopLevelHash(cleanedStmts, hashVal);
                    wasRemapped3dProbe = true;
                }

                if (hasTexSwap)
                {
                    totalTextureSwaps++;
                }

                rawTexOverrides.Add((
                    doc.SourcePath,
                    sec with { Statements = cleanedStmts },
                    hashVal.ToLowerInvariant(),
                    hasTexSwap,
                    wasRemapped3dProbe));
            }
        }

        if (totalTextureSwaps == 0)
        {
            return false;
        }

        var warnings = new List<string>();
        var blockingReasons = new List<string>();

        // 6. Migrate orphaned state variables from pruned DX11 ShaderOverrides (such as `$combat = 3`) onto combat UI texture overrides.
        if (prunedShaderOverrideNames.Count > 0)
        {
            var survivingWrittenVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in rawTexOverrides)
            {
                CollectWrittenVariables(item.Section.Statements, survivingWrittenVars);
            }
            foreach (var doc in meg.Documents)
            {
                foreach (var sec in doc.Sections.Where(s => s.Kind is IniSectionKind.Key or IniSectionKind.CommandList))
                {
                    if (!prunedHelpCallables.Contains(sec.Name))
                    {
                        CollectWrittenVariables(sec.Statements, survivingWrittenVars);
                    }
                }
            }

            var orphanedVarAssignments = prunedShaderOverrideAssignments
                .Where(x => !survivingWrittenVars.Contains(x.Assignment.LeftTarget))
                .GroupBy(x => x.Assignment.LeftTarget, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First().Assignment)
                .ToList();

            if (orphanedVarAssignments.Count > 0)
            {
                // Hashes that also appear in non-combat menu sections (e.g. `8eb0249e` shared between Menu Small_icon and Combat icon)
                // must NOT trigger `$combat = 3` when drawn inside the menu.
                var nonCombatHashes = rawTexOverrides
                    .Where(x => !x.WasRemapped3dProbe
                                && !x.SourceIni.Contains("combat", StringComparison.OrdinalIgnoreCase)
                                && !x.Section.Name.Contains("combat", StringComparison.OrdinalIgnoreCase)
                                && !x.Section.Name.Contains("chain_atk", StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Hash)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var migratedCount = 0;
                for (var i = 0; i < rawTexOverrides.Count; i++)
                {
                    var item = rawTexOverrides[i];
                    if (item.WasRemapped3dProbe || !item.HasTextureSwap || nonCombatHashes.Contains(item.Hash)) continue;
                    var isCombatRelated = item.SourceIni.Contains("combat", StringComparison.OrdinalIgnoreCase)
                                          || item.Section.Name.Contains("combat", StringComparison.OrdinalIgnoreCase)
                                          || item.Section.Name.Contains("chain_atk", StringComparison.OrdinalIgnoreCase);
                    if (!isCombatRelated) continue;

                    // Do not inject `$combat = 3` into a section whose entire body is gated ONLY on `if $combat`!
                    if (IsEntirelyGatedOnAnyVariable(item.Section.Statements, orphanedVarAssignments.Select(a => a.LeftTarget)))
                    {
                        continue;
                    }

                    var updatedStmts = new List<IniStmtNode>(item.Section.Statements.Count + orphanedVarAssignments.Count);
                    foreach (var st in item.Section.Statements)
                    {
                        updatedStmts.Add(st);
                        if (st is IniAssignmentStmt a && a.LeftTarget.Equals("hash", StringComparison.OrdinalIgnoreCase))
                        {
                            updatedStmts.AddRange(orphanedVarAssignments);
                        }
                    }
                    rawTexOverrides[i] = item with { Section = item.Section with { Statements = updatedStmts } };
                    migratedCount++;
                }

                var varList = string.Join(", ", orphanedVarAssignments.Select(a => a.LeftTarget));
                warnings.Add(migratedCount > 0
                    ? $"已移除仅支持 DX11 的着色器段 [{string.Join(", ", prunedShaderOverrideNames)}]，并将状态变量 ({varList}) 自动迁移至 {migratedCount} 个战斗 UI 贴图探针。"
                    : $"已移除仅支持 DX11 的着色器段 [{string.Join(", ", prunedShaderOverrideNames)}]（状态变量 {varList} 在 DX12 下保持默认值）。");
            }
            else
            {
                warnings.Add($"已自动移除仅支持 DX11 的着色器段 [{string.Join(", ", prunedShaderOverrideNames)}]。");
            }
        }

        // 7. Classify static vs dynamic UI overrides and deduplicate sanitized section names.
        var hashOccurrenceCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in rawTexOverrides)
        {
            hashOccurrenceCounts[item.Hash] = hashOccurrenceCounts.TryGetValue(item.Hash, out var c) ? c + 1 : 1;
        }

        var staticCount = 0;
        var dynamicCount = 0;
        var remappedProbes = 0;
        var requiresUiSpriteRegex = false;
        var usedSectionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalizedTexOverrideSections = new List<IniSectionNode>(rawTexOverrides.Count);

        foreach (var item in rawTexOverrides)
        {
            if (item.WasRemapped3dProbe)
            {
                remappedProbes++;
            }

            var isPureUnconditionalThis = item.HasTextureSwap
                && !item.WasRemapped3dProbe
                && hashOccurrenceCounts[item.Hash] == 1
                && IsPureUnconditionalThisSection(item.Section.Statements);

            if (isPureUnconditionalThis)
            {
                staticCount++;
            }
            else if (!item.WasRemapped3dProbe)
            {
                dynamicCount++;
                requiresUiSpriteRegex = true;
            }

            var safeName = AllocateUniqueSectionName(SanitizeSectionName(item.Section.Name), usedSectionNames);
            normalizedTexOverrideSections.Add(item.Section with { Name = safeName });
        }

        // 8. Collect surviving [CommandList*], [Key*], [Present], and [Constants].
        var survivingCommandLists = new List<IniSectionNode>();
        var survivingKeys = new List<IniSectionNode>();
        var presentStatements = new List<IniStmtNode>();
        var declaredGlobals = new Dictionary<string, IniVarDeclStmt>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                switch (sec.Kind)
                {
                    case IniSectionKind.Constants:
                        foreach (var st in sec.Statements)
                        {
                            if (st is IniVarDeclStmt vd && vd.VariableName.StartsWith('$'))
                            {
                                var normalizedDecl = string.IsNullOrWhiteSpace(vd.InitialValueExpr)
                                    ? vd with { IsGlobal = true, InitialValueExpr = "0" }
                                    : vd with { IsGlobal = true };
                                if (!declaredGlobals.ContainsKey(vd.VariableName)
                                    || !string.IsNullOrWhiteSpace(vd.InitialValueExpr))
                                {
                                    declaredGlobals[vd.VariableName] = normalizedDecl;
                                }
                            }
                        }
                        break;

                    case IniSectionKind.Present:
                    {
                        var cleaned = SanitizeStatements(sec.Statements, meg, prunedHelpCallables, out _);
                        presentStatements.AddRange(cleaned);
                        break;
                    }

                    case IniSectionKind.Key:
                    {
                        var cleaned = SanitizeStatements(sec.Statements, meg, prunedHelpCallables, out _);
                        if (cleaned.Count > 0)
                        {
                            var safeKeyName = AllocateUniqueSectionName(SanitizeSectionName(sec.Name), usedSectionNames);
                            survivingKeys.Add(sec with { Name = safeKeyName, Statements = cleaned });
                        }
                        break;
                    }

                    case IniSectionKind.CommandList:
                    {
                        if (prunedHelpCallables.Contains(sec.Name)) break;
                        var cleaned = SanitizeStatements(sec.Statements, meg, prunedHelpCallables, out _);
                        if (cleaned.Count > 0)
                        {
                            var safeClName = AllocateUniqueSectionName(SanitizeSectionName(sec.Name), usedSectionNames);
                            survivingCommandLists.Add(sec with { Name = safeClName, Statements = cleaned });
                        }
                        break;
                    }
                }
            }
        }

        // 9. Rewrite any `run = CommandList...` targets whose section name had whitespace normalized.
        var callableRenameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections.Where(s => s.Kind == IniSectionKind.CommandList && !prunedHelpCallables.Contains(s.Name)))
            {
                var safe = SanitizeSectionName(sec.Name);
                if (!safe.Equals(sec.Name, StringComparison.Ordinal))
                {
                    callableRenameMap[sec.Name] = safe;
                }
            }
        }
        if (callableRenameMap.Count > 0)
        {
            for (var i = 0; i < normalizedTexOverrideSections.Count; i++)
            {
                normalizedTexOverrideSections[i] = normalizedTexOverrideSections[i] with
                {
                    Statements = RewriteRunTargets(normalizedTexOverrideSections[i].Statements, callableRenameMap)
                };
            }
            for (var i = 0; i < survivingCommandLists.Count; i++)
            {
                survivingCommandLists[i] = survivingCommandLists[i] with
                {
                    Statements = RewriteRunTargets(survivingCommandLists[i].Statements, callableRenameMap)
                };
            }
            for (var i = 0; i < survivingKeys.Count; i++)
            {
                survivingKeys[i] = survivingKeys[i] with
                {
                    Statements = RewriteRunTargets(survivingKeys[i].Statements, callableRenameMap)
                };
            }
            presentStatements = RewriteRunTargets(presentStatements, callableRenameMap);
        }

        // 9b. Collect all referenced Resource* names and verify texture files exist in VFS.
        var referencedResourceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sec in normalizedTexOverrideSections.Concat(survivingCommandLists))
        {
            CollectReferencedResources(sec.Statements, referencedResourceNames);
        }
        CollectReferencedResources(presentStatements, referencedResourceNames);

        var referencedFiles = new Dictionary<string, (string VfsKey, string PackageRelativeWinPath)>(StringComparer.OrdinalIgnoreCase);
        var usedPackageRelPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var commonVfsRoot = ComputeCommonVfsRootFolder(referencedResourceNames, meg);

        foreach (var resName in referencedResourceNames.OrderBy(r => r, StringComparer.OrdinalIgnoreCase))
        {
            if (!meg.Resources.TryGetValue(resName, out var resNode))
            {
                blockingReasons.Add($"UI 贴图包引用了未定义的资源段 [{resName}]。");
                continue;
            }

            if (string.IsNullOrWhiteSpace(resNode.ResolvedVfsPath) || !meg.Vfs.HasBytes(resNode.ResolvedVfsPath))
            {
                var rawFn = resNode.Properties.GetValueOrDefault("filename") ?? resName;
                blockingReasons.Add($"找不到资源 [{resName}] 引用的贴图文件：{rawFn}");
                continue;
            }

            var vfsKey = resNode.ResolvedVfsPath;
            var relSub = StripLeadingFolder(vfsKey, commonVfsRoot);
            var safeSubWin = SanitizeRelativeTexturePath(relSub);
            var pkgRelWin = @"PortTextures\" + safeSubWin;

            // Disambiguate if two distinct VFS files map to the same normalized relative path.
            if (usedPackageRelPaths.TryGetValue(pkgRelWin, out var existingVfs)
                && !existingVfs.Equals(vfsKey, StringComparison.OrdinalIgnoreCase))
            {
                var dir = Path.GetDirectoryName(pkgRelWin) ?? "PortTextures";
                var stem = Path.GetFileNameWithoutExtension(pkgRelWin);
                var ext = Path.GetExtension(pkgRelWin);
                var idx = 2;
                while (usedPackageRelPaths.TryGetValue(pkgRelWin, out var clash)
                       && !clash.Equals(vfsKey, StringComparison.OrdinalIgnoreCase))
                {
                    pkgRelWin = Path.Combine(dir, $"{stem}_{idx}{ext}");
                    idx++;
                }
            }

            usedPackageRelPaths[pkgRelWin] = vfsKey;
            referencedFiles[resName] = (vfsKey, pkgRelWin);
        }

        // 10. Assemble final ordered AST sections & ensure all referenced $variables are declared in [Constants].
        var finalSections = new List<IniSectionNode>();

        var allReferencedVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sec in normalizedTexOverrideSections.Concat(survivingCommandLists).Concat(survivingKeys))
        {
            CollectReferencedVariables(sec.Statements, allReferencedVars);
        }
        CollectReferencedVariables(presentStatements, allReferencedVars);

        foreach (var v in allReferencedVars.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (!declaredGlobals.ContainsKey(v))
            {
                declaredGlobals[v] = new IniVarDeclStmt(0, IsGlobal: true, IsPersist: false, IsLocal: false, VariableName: v, InitialValueExpr: "0");
            }
        }

        if (declaredGlobals.Count > 0)
        {
            // Drop unused $creditinfo left over from pruned help.ini notifications.
            var activeGlobals = declaredGlobals.Values
                .Where(g => allReferencedVars.Contains(g.VariableName)
                            || (!g.VariableName.Equals("$creditinfo", StringComparison.OrdinalIgnoreCase)
                                && !g.VariableName.EndsWith("_creditinfo", StringComparison.OrdinalIgnoreCase)))
                .Cast<IniStmtNode>()
                .ToList();
            if (activeGlobals.Count > 0)
            {
                finalSections.Add(new IniSectionNode("Constants", IniSectionKind.Constants, 0, 0, activeGlobals));
            }
        }

        if (presentStatements.Count > 0)
        {
            finalSections.Add(new IniSectionNode("Present", IniSectionKind.Present, 0, 0, presentStatements));
        }

        finalSections.AddRange(survivingKeys);

        if (requiresUiSpriteRegex)
        {
            var regexStmts = new List<IniStmtNode>
            {
                new IniAssignmentStmt(0, IniStmtPhase.Normal, "shader_model", "ps_6_0 ps_6_1 ps_6_2 ps_6_3 ps_6_4 ps_6_5 ps_6_6 ps_6_7"),
                new IniAssignmentStmt(0, IniStmtPhase.Normal, "exclude_hash", "9f1b977b924fa1f7"),
                new IniAssignmentStmt(0, IniStmtPhase.Normal, "checktextureoverride", "ps-t0"),
                new IniAssignmentStmt(0, IniStmtPhase.Normal, "checktextureoverride", "ps-t1"),
                new IniAssignmentStmt(0, IniStmtPhase.Normal, "checktextureoverride", "ps-t2")
            };
            const string uiSpritePsPattern =
                @"\A;\r?\n; Input signature:(?:(?!; Output signature:)[\s\S])*?; COLOR ";
            finalSections.Add(new IniSectionNode("ShaderRegex_PbUiSpritePs", IniSectionKind.ShaderRegex, 0, 0, regexStmts));
            finalSections.Add(new IniSectionNode(
                "ShaderRegex_PbUiSpritePs.Pattern",
                IniSectionKind.ShaderRegexPattern,
                0,
                0,
                [],
                RawPayloadBody: uiSpritePsPattern + "\n"));
        }

        finalSections.AddRange(normalizedTexOverrideSections);
        finalSections.AddRange(survivingCommandLists);

        foreach (var (resName, (_, pkgRelWin)) in referencedFiles.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            var resNode = meg.Resources[resName];
            var resStmts = new List<IniStmtNode>();
            foreach (var st in resNode.Section.Statements)
            {
                if (st is IniAssignmentStmt a)
                {
                    if (a.LeftTarget.Equals("filename", StringComparison.OrdinalIgnoreCase))
                    {
                        resStmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "filename", pkgRelWin));
                    }
                    else
                    {
                        resStmts.Add(a);
                    }
                }
            }

            if (!resStmts.Any(s => s is IniAssignmentStmt a && a.LeftTarget.Equals("filename", StringComparison.OrdinalIgnoreCase)))
            {
                resStmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "filename", pkgRelWin));
            }

            finalSections.Add(new IniSectionNode(resName, IniSectionKind.Resource, 0, 0, resStmts));
        }

        var readiness = blockingReasons.Count > 0
            ? AutoConvertReadiness.NeedsManualOrAi
            : (warnings.Count > 0 ? AutoConvertReadiness.ReadyWithWarnings : AutoConvertReadiness.Ready);

        var report = new AutoConvertPreflightReport(
            Readiness: readiness,
            SourcePath: Path.GetFullPath(sourcePath),
            MatchedSkin: null,
            MatchedMeshCount: 0,
            UnmatchedMeshCount: 0,
            PureTextureOverrideCount: staticCount + dynamicCount,
            HasCustomHlslShader: false,
            BlockingReasons: blockingReasons,
            Warnings: warnings,
            MeshPlans: [],
            IsUiTexturePack: true,
            DynamicUiOverrideCount: dynamicCount,
            RemappedCharacterProbeCount: remappedProbes);

        plan = new V4UiTexturePackPlan(
            Report: report,
            StaticTextureOverrideCount: staticCount,
            DynamicTextureOverrideCount: dynamicCount,
            RemappedCharacterProbeCount: remappedProbes,
            RequiresUiSpriteShaderRegex: requiresUiSpriteRegex,
            EmittedSections: finalSections,
            ReferencedTextureFiles: referencedFiles);

        return true;
    }

    public static BuiltPackageInfo EmitPackage(
        ModExecutionGraph meg,
        V4UiTexturePackPlan plan,
        string pkgRoot,
        AutoConvertOptions options)
    {
        Directory.CreateDirectory(pkgRoot);

        // 1. Copy only referenced texture files (prunes unused alternative DDS variants).
        var referencedVfsSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, (vfsKey, pkgRelWin)) in plan.ReferencedTextureFiles)
        {
            referencedVfsSet.Add(vfsKey);
            var dstFull = Path.Combine(pkgRoot, pkgRelWin.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dstFull)!);
            File.WriteAllBytes(dstFull, meg.Vfs.ReadBytes(vfsKey));
        }

        var totalImageCountInVfs = meg.Vfs.AllKeys.Count(k => ImageExtensions.Contains(Path.GetExtension(k)));
        var prunedAssetCount = Math.Max(0, totalImageCountInVfs - referencedVfsSet.Count);

        // 2. Copy preview image if provided or embedded in source archive (excluding actual shader/UI texture assets).
        if (!string.IsNullOrWhiteSpace(options.PreviewImagePath) && File.Exists(options.PreviewImagePath))
        {
            var ext = Path.GetExtension(options.PreviewImagePath).ToLowerInvariant();
            if (string.IsNullOrEmpty(ext)) ext = ".png";
            File.Copy(options.PreviewImagePath, Path.Combine(pkgRoot, "preview" + ext), overwrite: true);
        }
        else
        {
            var previewKey = meg.Vfs.AllKeys.FirstOrDefault(k =>
                !referencedVfsSet.Contains(k)
                && Path.GetFileNameWithoutExtension(k).Contains("preview", StringComparison.OrdinalIgnoreCase)
                && (k.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                    || k.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                    || k.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                    || k.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
                && meg.Vfs.HasBytes(k));
            if (previewKey is not null)
            {
                var ext = Path.GetExtension(previewKey).ToLowerInvariant();
                File.WriteAllBytes(Path.Combine(pkgRoot, "preview" + ext), meg.Vfs.ReadBytes(previewKey));
            }
        }

        // 3. Build deterministic ModId & Display Title.
        var rawStem = !string.IsNullOrWhiteSpace(options.ModName)
            ? options.ModName.Trim()
            : Path.GetFileNameWithoutExtension(meg.SourcePath.TrimEnd('\\', '/'));
        var cleanedTitle = Regex.Replace(rawStem, @"_[0-9a-f]{5}$", string.Empty, RegexOptions.IgnoreCase).Trim();
        if (string.IsNullOrWhiteSpace(cleanedTitle)) cleanedTitle = "UI Texture Mod";
        var displayTitle = cleanedTitle.Contains("(DX12", StringComparison.OrdinalIgnoreCase)
            ? cleanedTitle
            : $"{cleanedTitle} (DX12 v4)";

        var modId = !string.IsNullOrWhiteSpace(options.ModId)
            ? options.ModId.Trim()
            : BuildUiModId(cleanedTitle, meg.SourcePath);

        // 4. Format port_v2.ini.
        var emittedDoc = new IniDocumentNode(
            SourcePath: "port_v2.ini",
            BaseDirPosix: string.Empty,
            DeclaredNamespace: null,
            HeaderStatements: [],
            Sections: plan.EmittedSections,
            Diagnostics: []);
        var bodyText = IniParser.FormatDocument(emittedDoc).Replace("\r\n", "\n").Replace("\n", "\r\n");

        var modeDesc = plan.RequiresUiSpriteShaderRegex
            ? $"Tier-2 Dynamic UI ({plan.StaticTextureOverrideCount} static + {plan.DynamicTextureOverrideCount} dynamic, {plan.RemappedCharacterProbeCount} 3D probes)"
            : $"Tier-1 Pure Static UI ({plan.StaticTextureOverrideCount} static overrides)";

        var header =
            "; Auto-converted to Project Bunny DX12 Native 2.0 (Converter V4 UI / 2D Texture Pack)\r\n" +
            $"; Package: {displayTitle}\r\n" +
            $"; Mode: {modeDesc}\r\n\r\n";

        var entryIniPath = Path.Combine(pkgRoot, "port_v2.ini");
        File.WriteAllText(entryIniPath, header + bodyText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // 5. Write mod.json manifest & .conversion-report.json.
        var manifest = new
        {
            format = Dx12ModService.FormatId,
            id = modId,
            name = displayTitle,
            entry = "port_v2.ini",
            character = "通用 / 全局",
            category = "Utility",
            sourceUrl = options.SourceUrl,
            notes = !string.IsNullOrWhiteSpace(options.Notes)
                ? options.Notes
                : $"免 AI 自动转换（UI / 2D 贴图包：静态 {plan.StaticTextureOverrideCount} 项，动态 {plan.DynamicTextureOverrideCount} 项）"
        };
        File.WriteAllText(
            Path.Combine(pkgRoot, Dx12ModService.PackageManifestName),
            JsonSerializer.Serialize(manifest, JsonOptions),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var convReport = new
        {
            converterVersion = "4.0-ui-texture-pack",
            sourcePackage = Path.GetFileName(meg.SourcePath),
            staticTextureOverrideCount = plan.StaticTextureOverrideCount,
            dynamicTextureOverrideCount = plan.DynamicTextureOverrideCount,
            remappedCharacterProbeCount = plan.RemappedCharacterProbeCount,
            requiresUiSpriteShaderRegex = plan.RequiresUiSpriteShaderRegex,
            referencedTextureCount = plan.ReferencedTextureFiles.Count,
            prunedUnreferencedAssetCount = prunedAssetCount,
            warnings = plan.Report.Warnings
        };
        File.WriteAllText(
            Path.Combine(pkgRoot, ".conversion-report.json"),
            JsonSerializer.Serialize(convReport, JsonOptions),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        return new BuiltPackageInfo(modId, entryIniPath);
    }

    private static string BuildUiModId(string title, string sourcePath)
    {
        var asciiSlug = Regex.Replace(title.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        if (string.IsNullOrWhiteSpace(asciiSlug))
        {
            asciiSlug = "pack";
        }
        if (asciiSlug.Length > 36)
        {
            asciiSlug = asciiSlug[..36].TrimEnd('-');
        }
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(title.ToLowerInvariant() + "|" + Path.GetFileName(sourcePath).ToLowerInvariant()));
        var shortHex = Convert.ToHexString(hashBytes)[..6].ToLowerInvariant();
        return $"ui-{asciiSlug}-{shortHex}-v4";
    }

    private static bool IsHelpNotificationSection(IniSectionNode sec)
    {
        if (sec.Name.Contains(@"ShaderFixes\help.ini", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return IsOnlyHelpNotificationStatements(sec.Statements);
    }

    private static bool IsOnlyHelpNotificationStatements(IReadOnlyList<IniStmtNode> stmts)
    {
        var anyHelp = false;
        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniAssignmentStmt a:
                    if (a.LeftTarget.Contains(@"help.ini\", StringComparison.OrdinalIgnoreCase)
                        || a.RightRawValue.Contains(@"help.ini\", StringComparison.OrdinalIgnoreCase)
                        || a.LeftTarget.Equals("$creditinfo", StringComparison.OrdinalIgnoreCase)
                        || a.LeftTarget.EndsWith("_creditinfo", StringComparison.OrdinalIgnoreCase))
                    {
                        anyHelp = true;
                    }
                    else
                    {
                        return false;
                    }
                    break;
                case IniRunStmt r:
                    if (r.TargetSection.Contains(@"help.ini\", StringComparison.OrdinalIgnoreCase))
                    {
                        anyHelp = true;
                    }
                    else
                    {
                        return false;
                    }
                    break;
                case IniIfChainStmt ic:
                    if (ic.Branches.All(b => IsOnlyHelpNotificationStatements(b.Body)))
                    {
                        anyHelp = true;
                    }
                    else
                    {
                        return false;
                    }
                    break;
                case IniUnknownStmt:
                    break;
                default:
                    return false;
            }
        }
        return anyHelp;
    }

    private static bool Contains3dGeometryOrMultiSlotMaterialDirectives(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniDrawStmt:
                    return true;

                case IniAssignmentStmt a:
                {
                    var key = a.LeftTarget.Trim();
                    if (key.Equals("ib", StringComparison.OrdinalIgnoreCase)
                        || key.StartsWith("vb", StringComparison.OrdinalIgnoreCase)
                        || key.Equals("match_first_index", StringComparison.OrdinalIgnoreCase)
                        || key.Equals("match_index_count", StringComparison.OrdinalIgnoreCase)
                        || key.Equals("match_vertex_count", StringComparison.OrdinalIgnoreCase)
                        || key.Equals("override_vertex_count", StringComparison.OrdinalIgnoreCase)
                        || key.Equals("override_byte_stride", StringComparison.OrdinalIgnoreCase)
                        || key.Equals("handling", StringComparison.OrdinalIgnoreCase)
                        || key.Contains(@"\ZZMI\", StringComparison.OrdinalIgnoreCase)
                        || key.StartsWith("vs-", StringComparison.OrdinalIgnoreCase)
                        || key.StartsWith("cs-", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    // Multi-slot PS texture bindings (ps-t1, ps-t2, ...) indicate 3D character PBR/Toon materials rather than 2D UI sprites.
                    if (key.StartsWith("ps-t", StringComparison.OrdinalIgnoreCase)
                        && !key.Equals("ps-t0", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                    break;
                }

                case IniRunStmt r:
                    if (r.TargetSection.Contains(@"\ZZMI\", StringComparison.OrdinalIgnoreCase)
                        || r.TargetSection.Contains("SlotFix", StringComparison.OrdinalIgnoreCase)
                        || r.TargetSection.Contains("ORFix", StringComparison.OrdinalIgnoreCase)
                        || r.TargetSection.Contains("RabbitFX", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                    break;

                case IniIfChainStmt ic:
                    foreach (var br in ic.Branches)
                    {
                        if (Contains3dGeometryOrMultiSlotMaterialDirectives(br.Body))
                        {
                            return true;
                        }
                    }
                    break;
            }
        }
        return false;
    }

    private static List<IniStmtNode> SanitizeStatements(
        IReadOnlyList<IniStmtNode> stmts,
        ModExecutionGraph meg,
        HashSet<string> prunedHelpCallables,
        out bool hasTextureSwap)
    {
        hasTextureSwap = false;
        var list = new List<IniStmtNode>(stmts.Count);
        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniUnknownStmt:
                    // Drop non-INI divider lines like `--------------------------------Overrides--------------------------------`.
                    continue;

                case IniRunStmt run:
                    if (run.TargetSection.Contains(@"help.ini\", StringComparison.OrdinalIgnoreCase)
                        || prunedHelpCallables.Contains(run.TargetSection))
                    {
                        continue;
                    }
                    list.Add(run);
                    break;

                case IniAssignmentStmt assign:
                {
                    if (assign.LeftTarget.Contains(@"help.ini\", StringComparison.OrdinalIgnoreCase)
                        || assign.RightRawValue.Contains(@"help.ini\", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (assign.LeftTarget.Equals("this", StringComparison.OrdinalIgnoreCase)
                        || assign.LeftTarget.Equals("ps-t0", StringComparison.OrdinalIgnoreCase))
                    {
                        var targetRes = StripRefModifier(assign.CleanTargetExpr ?? assign.RightRawValue);
                        if (Is2dImageResource(meg, targetRes))
                        {
                            hasTextureSwap = true;
                            list.Add(new IniAssignmentStmt(
                                assign.LineNumber,
                                assign.Phase,
                                LeftTarget: "this",
                                RightRawValue: targetRes,
                                Modifier: IniBindModifier.Direct,
                                NoViewCache: false,
                                UnlessNull: false,
                                CleanTargetExpr: targetRes));
                            continue;
                        }
                    }

                    list.Add(assign);
                    break;
                }

                case IniIfChainStmt ic:
                {
                    var branches = new List<IniIfBranch>(ic.Branches.Count);
                    foreach (var br in ic.Branches)
                    {
                        var subBody = SanitizeStatements(br.Body, meg, prunedHelpCallables, out var branchSwap);
                        if (branchSwap) hasTextureSwap = true;
                        if (subBody.Count > 0)
                        {
                            branches.Add(br with { Body = subBody });
                        }
                    }
                    if (branches.Count > 0)
                    {
                        list.Add(ic with { Branches = branches });
                    }
                    break;
                }

                default:
                    list.Add(st);
                    break;
            }
        }
        return list;
    }

    private static bool Is2dImageResource(ModExecutionGraph meg, string resourceName)
    {
        if (string.IsNullOrWhiteSpace(resourceName) || !meg.Resources.TryGetValue(resourceName, out var node))
        {
            return false;
        }
        if (node.Properties.TryGetValue("filename", out var fn) && !string.IsNullOrWhiteSpace(fn))
        {
            return ImageExtensions.Contains(Path.GetExtension(fn.Trim()));
        }
        return false;
    }

    private static string StripRefModifier(string raw)
    {
        var t = raw.Trim();
        if (t.StartsWith("ref ", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("ref\t", StringComparison.OrdinalIgnoreCase))
        {
            return t[3..].Trim();
        }
        return t;
    }

    private static string? FindTopLevelHash(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var st in stmts)
        {
            if (st is IniAssignmentStmt a && a.LeftTarget.Equals("hash", StringComparison.OrdinalIgnoreCase))
            {
                return a.RightRawValue.Trim();
            }
        }
        return null;
    }

    private static List<IniStmtNode> ReplaceTopLevelHash(IReadOnlyList<IniStmtNode> stmts, string newHash)
    {
        var outList = new List<IniStmtNode>(stmts.Count);
        foreach (var st in stmts)
        {
            if (st is IniAssignmentStmt a && a.LeftTarget.Equals("hash", StringComparison.OrdinalIgnoreCase))
            {
                outList.Add(a with { RightRawValue = newHash, CleanTargetExpr = newHash });
            }
            else
            {
                outList.Add(st);
            }
        }
        return outList;
    }

    private static bool IsPureUnconditionalThisSection(IReadOnlyList<IniStmtNode> stmts)
    {
        var hasHash = false;
        var thisCount = 0;
        foreach (var st in stmts)
        {
            if (st is not IniAssignmentStmt a || a.Phase != IniStmtPhase.Normal)
            {
                return false;
            }
            if (a.LeftTarget.Equals("hash", StringComparison.OrdinalIgnoreCase))
            {
                hasHash = true;
            }
            else if (a.LeftTarget.Equals("this", StringComparison.OrdinalIgnoreCase))
            {
                thisCount++;
            }
            else if (a.LeftTarget.Equals("match_priority", StringComparison.OrdinalIgnoreCase))
            {
                // Allowed on single-hash static replacements in DX12StaticTextureReplacementTable.
            }
            else
            {
                return false;
            }
        }
        return hasHash && thisCount == 1;
    }

    private static bool IsEntirelyGatedOnAnyVariable(IReadOnlyList<IniStmtNode> stmts, IEnumerable<string> varNames)
    {
        var varSet = new HashSet<string>(varNames, StringComparer.OrdinalIgnoreCase);
        var nonHashStmts = stmts.Where(s => !(s is IniAssignmentStmt a && a.LeftTarget.Equals("hash", StringComparison.OrdinalIgnoreCase))).ToList();
        if (nonHashStmts.Count == 0) return false;
        return nonHashStmts.All(s =>
            s is IniIfChainStmt ic
            && ic.Branches.All(b =>
                !string.IsNullOrWhiteSpace(b.ConditionRaw)
                && VarTokenRegex.Matches(b.ConditionRaw).Any(m => varSet.Contains(m.Value))));
    }

    private static Dictionary<string, (string Dx12IbHash, string CharacterName)> BuildDx11CharacterHashLookup(
        IReadOnlyList<CharacterProfile> profiles)
    {
        var map = new Dictionary<string, (string Dx12IbHash, string CharacterName)>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in profiles)
        {
            foreach (var skin in p.Skins)
            {
                foreach (var part in skin.Parts)
                {
                    if (string.IsNullOrWhiteSpace(part.Dx12IbHash)) continue;
                    foreach (var h in part.KnownDx11Hashes ?? [])
                    {
                        if (!string.IsNullOrWhiteSpace(h)) map.TryAdd(h.Trim(), (part.Dx12IbHash.Trim(), p.DisplayName));
                    }
                    foreach (var h in part.KnownDx11VbHashes ?? [])
                    {
                        if (!string.IsNullOrWhiteSpace(h)) map.TryAdd(h.Trim(), (part.Dx12IbHash.Trim(), p.DisplayName));
                    }
                }
            }
        }
        return map;
    }

    private static void CollectWrittenVariables(IReadOnlyList<IniStmtNode> stmts, HashSet<string> written)
    {
        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniAssignmentStmt a when a.LeftTarget.StartsWith('$'):
                    written.Add(a.LeftTarget.Trim());
                    break;
                case IniIfChainStmt ic:
                    foreach (var br in ic.Branches) CollectWrittenVariables(br.Body, written);
                    break;
            }
        }
    }

    private static void CollectReferencedVariables(IReadOnlyList<IniStmtNode> stmts, HashSet<string> vars)
    {
        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniVarDeclStmt vd when vd.VariableName.StartsWith('$'):
                    vars.Add(vd.VariableName);
                    if (!string.IsNullOrEmpty(vd.InitialValueExpr))
                    {
                        foreach (Match m in VarTokenRegex.Matches(vd.InitialValueExpr)) vars.Add(m.Value);
                    }
                    break;
                case IniAssignmentStmt a:
                    foreach (Match m in VarTokenRegex.Matches(a.LeftTarget)) vars.Add(m.Value);
                    foreach (Match m in VarTokenRegex.Matches(a.RightRawValue)) vars.Add(m.Value);
                    break;
                case IniIfChainStmt ic:
                    foreach (var br in ic.Branches)
                    {
                        if (!string.IsNullOrEmpty(br.ConditionRaw))
                        {
                            foreach (Match m in VarTokenRegex.Matches(br.ConditionRaw)) vars.Add(m.Value);
                        }
                        CollectReferencedVariables(br.Body, vars);
                    }
                    break;
            }
        }
    }

    private static void CollectReferencedResources(IReadOnlyList<IniStmtNode> stmts, HashSet<string> resources)
    {
        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniAssignmentStmt a:
                {
                    var rhs = StripRefModifier(a.CleanTargetExpr ?? a.RightRawValue);
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        resources.Add(rhs);
                    }
                    break;
                }
                case IniIfChainStmt ic:
                    foreach (var br in ic.Branches) CollectReferencedResources(br.Body, resources);
                    break;
            }
        }
    }

    private static List<IniStmtNode> RewriteRunTargets(
        IReadOnlyList<IniStmtNode> stmts,
        Dictionary<string, string> renameMap)
    {
        var outList = new List<IniStmtNode>(stmts.Count);
        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniRunStmt r when renameMap.TryGetValue(r.TargetSection.Trim(), out var renamed):
                    outList.Add(r with { TargetSection = renamed });
                    break;
                case IniIfChainStmt ic:
                    outList.Add(ic with
                    {
                        Branches = ic.Branches.Select(b => b with { Body = RewriteRunTargets(b.Body, renameMap) }).ToList()
                    });
                    break;
                default:
                    outList.Add(st);
                    break;
            }
        }
        return outList;
    }

    private static string SanitizeSectionName(string raw)
    {
        var trimmed = raw.Trim();
        var collapsed = SectionSpaceRegex.Replace(trimmed, "_");
        return collapsed;
    }

    private static string AllocateUniqueSectionName(string baseName, HashSet<string> used)
    {
        if (used.Add(baseName))
        {
            return baseName;
        }
        var idx = 2;
        while (true)
        {
            var candidate = $"{baseName}_{idx}";
            if (used.Add(candidate))
            {
                return candidate;
            }
            idx++;
        }
    }

    private static string? ComputeCommonVfsRootFolder(IEnumerable<string> resourceNames, ModExecutionGraph meg)
    {
        string? common = null;
        foreach (var name in resourceNames)
        {
            if (!meg.Resources.TryGetValue(name, out var node) || string.IsNullOrWhiteSpace(node.ResolvedVfsPath))
            {
                continue;
            }
            var slash = node.ResolvedVfsPath.IndexOf('/');
            if (slash <= 0)
            {
                return null;
            }
            var firstSeg = node.ResolvedVfsPath[..slash];
            if (common is null)
            {
                common = firstSeg;
            }
            else if (!common.Equals(firstSeg, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }
        return common;
    }

    private static string StripLeadingFolder(string vfsPosixPath, string? commonRoot)
    {
        var p = vfsPosixPath.TrimStart('/');
        if (!string.IsNullOrEmpty(commonRoot)
            && p.StartsWith(commonRoot + "/", StringComparison.OrdinalIgnoreCase))
        {
            var stripped = p[(commonRoot.Length + 1)..];
            if (!string.IsNullOrWhiteSpace(stripped))
            {
                return stripped;
            }
        }
        return p;
    }

    private static string SanitizeRelativeTexturePath(string relPosix)
    {
        var segments = relPosix
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s != "." && s != "..")
            .Select(s =>
            {
                var invalid = Path.GetInvalidFileNameChars();
                var sb = new StringBuilder(s.Length);
                foreach (var ch in s)
                {
                    sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
                }
                return sb.ToString().Trim();
            })
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToArray();

        return segments.Length == 0 ? "texture.dds" : string.Join('\\', segments);
    }
}
