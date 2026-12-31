using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Result of direct AST-level semantic analysis on a <see cref="ModExecutionGraph"/>.
/// Pairs the parity-compatible <see cref="Dx11FrontendIr"/> with reference-keyed AST provenance maps
/// so downstream passes never re-parse serialized INI text.
/// </summary>
internal sealed record V4SemanticAnalysisResult(
    Dx11FrontendIr Frontend,
    IReadOnlyDictionary<IbDrawInfo, IReadOnlyList<IniSectionNode>> IbDrawSourceSections,
    IReadOnlyDictionary<PureTexOverrideInfo, IniSectionNode> PureTexSourceSections,
    IReadOnlyDictionary<VbGroupInfo, IniSectionNode> VbGroupSourceSections,
    IReadOnlyDictionary<IniSectionNode, IniDocumentNode> SectionToDocument,
    IReadOnlyList<IniSectionNode> PresentSections,
    IReadOnlyList<IniSectionNode> ConstantsSections,
    IReadOnlyList<IniSectionNode> KeySections,
    IReadOnlySet<IniSectionNode> NormalizedPassiveFlagProbes);

/// <summary>
/// Phase 1 AST semantic analyzer replacing the <c>BuildNormalizedOverlayVfs -&gt; Dx11ModFrontend.Parse</c>
/// text round-trip on the Converter V4 path.
/// </summary>
internal static class V4SemanticAnalyzer
{
    private static readonly Regex AssignableKeyRegex = new(
        @"^[\w.\\-]+$",
        RegexOptions.Compiled);

    private static readonly Regex ActiveFlagNameRegex = new(
        @"^\$[A-Za-z0-9_]*active[A-Za-z0-9_]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PositiveIntPrefixRegex = new(
        @"^[1-9]\d*\b",
        RegexOptions.Compiled);

    private static readonly Regex ZzmiSlotTargetRegex = new(
        @"^(?!Resource\\RabbitFX\\GlowMap\b)Resource\\(?:ZZMI|RabbitFX)\\(?:Diffuse|NormalMap|LightMap|MaterialMap|GlowMap)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RunLineExpandRegex = new(
        @"^[ \t]*run[ \t]*=[ \t]*([^;\r\n]+?)[ \t]*(?:;.*)?\r?$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static V4SemanticAnalysisResult Analyze(
        ModExecutionGraph meg,
        IEnumerable<string>? extraActiveFlags = null,
        IEnumerable<string>? extraValidCallableSections = null)
    {
        var vfs = meg.Vfs;
        var blockers = new List<string>();
        var warnings = new List<string>();

        var ibDrawSources = new Dictionary<IbDrawInfo, IReadOnlyList<IniSectionNode>>(ReferenceEqualityComparer.Instance);
        var pureTexSources = new Dictionary<PureTexOverrideInfo, IniSectionNode>(ReferenceEqualityComparer.Instance);
        var vbGroupSources = new Dictionary<VbGroupInfo, IniSectionNode>(ReferenceEqualityComparer.Instance);
        var sectionToDoc = new Dictionary<IniSectionNode, IniDocumentNode>(ReferenceEqualityComparer.Instance);
        var presentSections = new List<IniSectionNode>();
        var constantsSections = new List<IniSectionNode>();
        var keySections = new List<IniSectionNode>();

        if (!meg.HasActiveInis)
        {
            blockers.Add("压缩包或目录中未找到有效的 .ini 配置文件。");
            var emptyIr = new Dx11FrontendIr(
                HasActiveInis: false,
                AnyDx12: false,
                HasCustomHlsl: false,
                Blockers: blockers,
                Warnings: warnings,
                Inis: [],
                VbGroups: [],
                TexcoordByHash: new Dictionary<string, (string Ini, string Res, string Body)>(StringComparer.OrdinalIgnoreCase),
                VlrByStem: new Dictionary<(string Ini, string Stem), string>(),
                IbDraws: [],
                PureTexOverrides: [],
                AllClassicTexByHash: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                AttachedClassicXxmiCount: 0,
                HasAnyZzmiTextureSlot: false,
                ResourcesByKey: new Dictionary<(string Ini, string Name), Dictionary<string, string>>(),
                ActiveFlagsToInject: [],
                ShapeKeyPipelines: new Dictionary<string, ShapeKeyPipeline>(StringComparer.OrdinalIgnoreCase),
                StrippedSectionNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                LiveMorphPipelines: new Dictionary<string, LiveMorphRetargetPipeline>(StringComparer.OrdinalIgnoreCase),
                TextureComputeShaders: new Dictionary<string, TextureComputeShaderInfo>(StringComparer.OrdinalIgnoreCase),
                IbWrapperHasDrawAutoHashes: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                IbWrapperHasUnconditionalSkipHashes: new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            return new V4SemanticAnalysisResult(
                emptyIr,
                ibDrawSources,
                pureTexSources,
                vbGroupSources,
                sectionToDoc,
                presentSections,
                constantsSections,
                keySections,
                new HashSet<IniSectionNode>(ReferenceEqualityComparer.Instance));
        }

        // Normalize passive cross-character presence probes BEFORE capturing any IniSectionNode provenance maps,
        // because ReplaceSectionStatements allocates new IniDocumentNode / IniSectionNode instances.
        var normalizedProbes = meg.AnyDx12
            ? new HashSet<IniSectionNode>(ReferenceEqualityComparer.Instance)
            : NormalizePassiveFlagProbes(meg);

        var docs = new List<ParsedIniDoc>(meg.Documents.Count);
        var hasCustomHlsl = false;
        var hlslNames = new List<string>();
        var uiOverlayShaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var gsShaderVfsPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uiTextGsVfsPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var gsStrippedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var customLbsSkinShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var customLbsStrippedCommandLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var shapeShaderSections = new Dictionary<string, (string IniPath, string BaseDir, string Name, string Body, bool IsAnim)>(StringComparer.OrdinalIgnoreCase);
        var customComputeShaders = new Dictionary<string, (string IniPath, string BaseDir, string Name, string Body)>(StringComparer.OrdinalIgnoreCase);
        var textureComputeShaders = new Dictionary<string, TextureComputeShaderInfo>(StringComparer.OrdinalIgnoreCase);

        var vbGroups = new List<VbGroupInfo>();
        var texcoordByHash = new Dictionary<string, (string Ini, string Res, string Body)>(StringComparer.OrdinalIgnoreCase);
        var texcoordByStem = new Dictionary<string, (string Ini, string Res, string Body, string Hash)>(StringComparer.OrdinalIgnoreCase);
        var vlrByStem = new Dictionary<(string Ini, string Stem), string>();
        var ibDraws = new List<IbDrawInfo>();
        var pureTexOverrides = new List<PureTexOverrideInfo>();
        var skipOnlyOverrides = new List<PureTexOverrideInfo>();
        var ibWrapperHasDrawAutoHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ibWrapperHasUnconditionalSkipHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var callableSectionBodies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var callableSectionNodes = new Dictionary<string, IniSectionNode>(StringComparer.OrdinalIgnoreCase);
        var resourcesByKey = new Dictionary<(string Ini, string Name), Dictionary<string, string>>();
        var allActiveFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasAnyZzmiTextureSlot = false;

        if (extraActiveFlags is not null)
        {
            foreach (var f in extraActiveFlags)
            {
                if (!string.IsNullOrWhiteSpace(f))
                {
                    allActiveFlags.Add(f);
                }
            }
        }

        // Note: ModExecutionGraph.Build already executed NamespaceResolver.ResolveAndFlatten
        // (guard unwrapping + namespace flattening + multi-INI collision isolation) when !AnyDx12.
        foreach (var doc in meg.Documents)
        {
            var iniPath = doc.SourcePath;
            var baseDir = doc.BaseDirPosix;
            var parsedSections = new List<(string Name, string Body)>(doc.Sections.Count);
            var sectionBodiesByNode = new Dictionary<IniSectionNode, string>(ReferenceEqualityComparer.Instance);

            // First pass per document: format section bodies once from AST and index callables/resources/shaders.
            foreach (var sec in doc.Sections)
            {
                sectionToDoc[sec] = doc;
                var body = IniParser.FormatSectionBody(sec);
                sectionBodiesByNode[sec] = body;
                parsedSections.Add((sec.Name, body));

                if (!hasAnyZzmiTextureSlot && ContainsZzmiTextureSlotAst(sec.Statements))
                {
                    hasAnyZzmiTextureSlot = true;
                }

                switch (sec.Kind)
                {
                    case IniSectionKind.Present:
                        presentSections.Add(sec);
                        break;
                    case IniSectionKind.Constants:
                        constantsSections.Add(sec);
                        break;
                    case IniSectionKind.Key:
                        keySections.Add(sec);
                        break;
                    case IniSectionKind.CommandList:
                        callableSectionBodies[sec.Name] = body;
                        callableSectionNodes[sec.Name] = sec;
                        break;
                    case IniSectionKind.Resource:
                        resourcesByKey[(iniPath, sec.Name.ToLowerInvariant())] = ExtractAssignments(sec);
                        break;
                    case IniSectionKind.CustomShader:
                        callableSectionBodies[sec.Name] = body;
                        callableSectionNodes[sec.Name] = sec;
                        if (Dx11IniSyntax.HlslShaderBindRegex.IsMatch(body))
                        {
                            var gsMatch = Regex.Match(body, @"^[ \t]*gs[ \t]*=[ \t]*(?!null\b)([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                            if (gsMatch.Success)
                            {
                                var gsVfs = vfs.ResolvePath(baseDir, gsMatch.Groups[1].Value.Trim());
                                if (HlslDx12Shim.Is2dUiOverlayShader(sec.Name, body))
                                {
                                    uiOverlayShaders[sec.Name] = body;
                                    if (gsVfs is not null) uiTextGsVfsPaths.Add(gsVfs);
                                }
                                else
                                {
                                    gsStrippedShaders.Add(sec.Name);
                                    if (gsVfs is not null) gsShaderVfsPaths.Add(gsVfs);
                                }
                            }
                            else if (HlslDx12Shim.Is2dUiOverlayShader(sec.Name, body))
                            {
                                uiOverlayShaders[sec.Name] = body;
                            }
                            else if (HlslDx12Shim.TryClassifyShapeKeyShader(vfs, baseDir, sec.Name, body, out var isAnim))
                            {
                                shapeShaderSections[sec.Name] = (iniPath, baseDir, sec.Name, body, isAnim);
                            }
                            else if (HlslDx12Shim.TryClassifyCustomLbsSkinningShader(vfs, baseDir, sec.Name, body))
                            {
                                customLbsSkinShaders.Add(sec.Name);
                            }
                            else
                            {
                                customComputeShaders[sec.Name] = (iniPath, baseDir, sec.Name, body);
                            }
                        }
                        break;
                }
            }

            // Build RawText once per document for ExternalLibraryAdapter / RabbitFX fallback compatibility.
            var rawText = IniParser.FormatDocument(doc);
            docs.Add(new ParsedIniDoc(iniPath, baseDir, rawText, parsedSections));

            // Second pass per document: classify TextureOverride sections directly from AST.
            var pendingSkinTexIbHashes = new List<string>();
            var pendingSkinTexGroupConsumed = false;
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind != IniSectionKind.TextureOverride)
                {
                    if (pendingSkinTexGroupConsumed)
                    {
                        pendingSkinTexIbHashes.Clear();
                        pendingSkinTexGroupConsumed = false;
                    }
                    continue;
                }

                var kv = ExtractAssignments(sec);
                if (!kv.TryGetValue("hash", out var rawHash)) continue;
                var hash = rawHash.Trim().ToLowerInvariant();
                var body = sectionBodiesByNode[sec];

                CollectActiveFlagAssignments(sec.Statements, allActiveFlags);

                kv.TryGetValue("vb0", out var vb0);
                kv.TryGetValue("vb1", out var vb1);
                kv.TryGetValue("vb2", out var vb2);
                kv.TryGetValue("ib", out var ibRes);

                vb0 = Dx11IniSyntax.CleanRef(vb0);
                vb1 = Dx11IniSyntax.CleanRef(vb1);
                vb2 = Dx11IniSyntax.CleanRef(vb2);
                ibRes = Dx11IniSyntax.CleanRef(ibRes);
                var isNullIb = string.Equals(ibRes, "null", StringComparison.OrdinalIgnoreCase);
                var isConditionalNullIb = false;
                if (isNullIb)
                {
                    ibRes = null;
                    if (!HasTopLevelAssignmentAst(sec.Statements, "ib") || Dx11IniSyntax.ContainsTextureBinding(body))
                    {
                        isNullIb = false;
                        isConditionalNullIb = true;
                    }
                }

                var hasVb02 = !string.IsNullOrEmpty(vb0) || !string.IsNullOrEmpty(vb2);
                var hasOnlyVb1 = !hasVb02 && !string.IsNullOrEmpty(vb1) && string.IsNullOrEmpty(ibRes) && !isNullIb;
                var effectiveVbBody = body;

                // Resolve indirect VB overrides delegating vb0/vb1/vb2 into a local CommandList_*.
                if ((string.IsNullOrEmpty(vb0) || string.IsNullOrEmpty(vb2)) && !hasOnlyVb1 && string.IsNullOrEmpty(ibRes) && !isNullIb)
                {
                    foreach (var rs in sec.Statements.OfType<IniRunStmt>())
                    {
                        if (rs.Phase != IniStmtPhase.Normal) continue;
                        var target = rs.TargetSection.Trim();
                        if (!target.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!callableSectionNodes.TryGetValue(target, out var cmdNode)) continue;
                        var cmdKv = ExtractAssignments(cmdNode);
                        if (cmdKv.ContainsKey("ib")) continue;
                        cmdKv.TryGetValue("vb0", out var cmdVb0);
                        cmdKv.TryGetValue("vb1", out var cmdVb1);
                        cmdKv.TryGetValue("vb2", out var cmdVb2);
                        cmdVb0 = Dx11IniSyntax.CleanRef(cmdVb0);
                        cmdVb1 = Dx11IniSyntax.CleanRef(cmdVb1);
                        cmdVb2 = Dx11IniSyntax.CleanRef(cmdVb2);
                        if (!string.IsNullOrEmpty(cmdVb0) || !string.IsNullOrEmpty(cmdVb1) || !string.IsNullOrEmpty(cmdVb2))
                        {
                            vb0 ??= cmdVb0;
                            vb1 ??= cmdVb1;
                            vb2 ??= cmdVb2;
                            effectiveVbBody = body + "\n" + callableSectionBodies[target];
                            hasVb02 = !string.IsNullOrEmpty(vb0) || !string.IsNullOrEmpty(vb2);
                            hasOnlyVb1 = !hasVb02 && !string.IsNullOrEmpty(vb1);
                            break;
                        }
                    }
                }

                if (hasOnlyVb1)
                {
                    pendingSkinTexIbHashes.Clear();
                    pendingSkinTexGroupConsumed = false;
                    texcoordByHash[hash] = (iniPath, vb1!, effectiveVbBody);
                    var stem = Dx11IniSyntax.ExtractMeshStem(sec.Name);
                    if (!string.IsNullOrEmpty(stem))
                    {
                        texcoordByStem[stem] = (iniPath, vb1!, effectiveVbBody, hash);
                    }
                    continue;
                }

                var isCombinedPreSkinAndIbDraw =
                    !string.IsNullOrEmpty(vb0)
                    && !string.IsNullOrEmpty(vb2)
                    && !string.IsNullOrEmpty(ibRes)
                    && !isNullIb
                    && Regex.IsMatch(effectiveVbBody, @"\bDRAW_TYPE\s*==\s*1\b", RegexOptions.IgnoreCase);

                if ((hasVb02
                     && string.IsNullOrEmpty(ibRes)
                     && (!isNullIb || (!kv.ContainsKey("match_first_index") && !kv.ContainsKey("match_index_count") && !Dx11IniSyntax.DrawIndexedRegex.IsMatch(body))))
                    || isCombinedPreSkinAndIbDraw)
                {
                    pendingSkinTexIbHashes.Clear();
                    pendingSkinTexGroupConsumed = false;
                    var variants = Dx11ModFrontend.ExtractVbVariants(effectiveVbBody);
                    var vbFlags = Dx11ModFrontend.ExtractTopLevelFlagAssignments(effectiveVbBody);
                    var vbExtraTextures = ExtractTopLevelPsTextureBindings(effectiveVbBody);
                    var so0Aliases = ExtractSo0AliasResources(effectiveVbBody);
                    var vg = new VbGroupInfo(iniPath, sec.Name, effectiveVbBody, hash, vb0, vb2, vb1, null, vbFlags, variants, null, vbExtraTextures, so0Aliases);
                    vbGroups.Add(vg);
                    vbGroupSources[vg] = sec;
                    if (!isCombinedPreSkinAndIbDraw)
                    {
                        continue;
                    }
                }

                if (customLbsSkinShaders.Count > 0 && string.IsNullOrEmpty(ibRes) && !isNullIb)
                {
                    string? lbsCmdName = null;
                    string? lbsBody = null;
                    foreach (var rs in EnumerateAllStatements(sec.Statements).OfType<IniRunStmt>())
                    {
                        if (rs.Phase != IniStmtPhase.Normal) continue;
                        var target = rs.TargetSection.Trim();
                        if (customLbsSkinShaders.Contains(target))
                        {
                            lbsBody = body;
                            break;
                        }
                        if (callableSectionNodes.TryGetValue(target, out var candidateNode)
                            && EnumerateAllStatements(candidateNode.Statements)
                                .OfType<IniRunStmt>()
                                .Any(cm => customLbsSkinShaders.Contains(cm.TargetSection.Trim())))
                        {
                            lbsCmdName = target;
                            lbsBody = callableSectionBodies[target];
                            break;
                        }
                    }

                    if (lbsBody is not null)
                    {
                        var lbsVariants = Dx11ModFrontend.ExtractVbVariants(
                            lbsBody,
                            posSlotRegex: @"^cs-t1\s*=\s*(?:(?:copy|ref)\s+)?([^\s;]+)",
                            blendSlotRegex: @"^cs-t2\s*=\s*(?:(?:copy|ref)\s+)?([^\s;]+)");
                        if (lbsVariants.Count > 0)
                        {
                            if (lbsCmdName is not null) customLbsStrippedCommandLists.Add(lbsCmdName);
                            var vbFlags = Dx11ModFrontend.ExtractTopLevelFlagAssignments(body);
                            var vbExtraTextures = ExtractTopLevelPsTextureBindings(body);
                            var vg = new VbGroupInfo(
                                iniPath,
                                sec.Name,
                                body,
                                hash,
                                lbsVariants[0].PositionResource,
                                lbsVariants[0].BlendResource,
                                vb1,
                                null,
                                vbFlags,
                                lbsVariants,
                                null,
                                vbExtraTextures,
                                []);
                            vbGroups.Add(vg);
                            vbGroupSources[vg] = sec;
                            continue;
                        }
                    }
                }

                if (sec.Name.Contains("VertexLimitRaise", StringComparison.OrdinalIgnoreCase))
                {
                    var vlrStem = Dx11IniSyntax.ExtractMeshStem(sec.Name);
                    if (!string.IsNullOrEmpty(vlrStem))
                    {
                        vlrByStem[(iniPath, vlrStem.ToLowerInvariant())] = hash;
                    }
                    continue;
                }

                var lodMatch = Dx11IniSyntax.LodNamedRangeRegex.Match(sec.Name);
                int? count = kv.TryGetValue("match_index_count", out var cStr) && int.TryParse(cStr, out var cVal)
                    ? cVal
                    : (lodMatch.Success ? int.Parse(lodMatch.Groups[1].Value) : null);
                var fVal = 0;
                var hasFirst = kv.TryGetValue("match_first_index", out var fStr) && int.TryParse(fStr, out fVal);
                var first = hasFirst ? fVal : (lodMatch.Success ? int.Parse(lodMatch.Groups[2].Value) : 0);

                var effectiveBody = isConditionalNullIb
                    ? Regex.Replace(body, @"^([ \t]*)ib[ \t]*=[ \t]*null\b", "$1handling = skip", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                    : body;

                if (string.IsNullOrEmpty(ibRes) && !isNullIb)
                {
                    var expanded = RunLineExpandRegex.Replace(
                        effectiveBody,
                        rm =>
                        {
                            var target = rm.Groups[1].Value.Trim();
                            if (!target.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                                || target.Equals("CommandListSkinTexture", StringComparison.OrdinalIgnoreCase)
                                || !callableSectionBodies.TryGetValue(target, out var cmdBody))
                            {
                                return rm.Value;
                            }
                            var cmdHasIb = Regex.IsMatch(cmdBody, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                            var cmdHasTex = Dx11IniSyntax.ContainsTextureBinding(cmdBody);
                            var cmdHasWrapperSkip = Regex.IsMatch(cmdBody, @"^[ \t]*handling[ \t]*=[ \t]*skip\b", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                                && Regex.IsMatch(cmdBody, @"^[ \t]*drawindexed[ \t]*=[ \t]*auto\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                            return (cmdHasIb || cmdHasTex || cmdHasWrapperSkip) ? cmdBody : rm.Value;
                        });
                    if (!ReferenceEquals(expanded, effectiveBody) && expanded != effectiveBody)
                    {
                        effectiveBody = expanded;
                        var firstIbM = Regex.Match(effectiveBody, @"^[ \t]*ib[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                        if (firstIbM.Success)
                        {
                            var candIb = Dx11IniSyntax.CleanRef(firstIbM.Groups[1].Value);
                            if (string.Equals(candIb, "null", StringComparison.OrdinalIgnoreCase)) isNullIb = true;
                            else if (!string.IsNullOrEmpty(candIb)) ibRes = candIb;
                        }
                    }
                }

                if (!string.IsNullOrEmpty(ibRes) || isNullIb || count.HasValue || hasFirst)
                {
                    pendingSkinTexIbHashes.Clear();
                    pendingSkinTexGroupConsumed = false;
                    var draw = new IbDrawInfo(iniPath, sec.Name, effectiveBody, hash, first, count, ibRes, vb1, isNullIb, []);
                    ibDraws.Add(draw);
                    ibDrawSources[draw] = [sec];
                }
                else if (Dx11IniSyntax.ContainsTextureBinding(effectiveBody)
                         || meg.SalvagedPsEpilogueByOverrideSection.ContainsKey(sec.Name))
                {
                    IReadOnlyList<string>? assocIbs = null;
                    if (pendingSkinTexIbHashes.Count > 0
                        && !Dx11IniSyntax.IsPureNullTextureHideBody(effectiveBody)
                        && Regex.IsMatch(effectiveBody, @"^[ \t]*this[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    {
                        assocIbs = pendingSkinTexIbHashes.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                        pendingSkinTexGroupConsumed = true;
                    }
                    else
                    {
                        pendingSkinTexIbHashes.Clear();
                        pendingSkinTexGroupConsumed = false;
                    }
                    var ptBody = sec.CommentLines is { Count: > 0 }
                        ? string.Join("\n", sec.CommentLines) + "\n" + effectiveBody
                        : effectiveBody;
                    var pt = new PureTexOverrideInfo(iniPath, sec.Name, ptBody, hash, AssociatedSkinTextureIbHashes: assocIbs);
                    pureTexOverrides.Add(pt);
                    pureTexSources[pt] = sec;
                }
                else if (Regex.IsMatch(effectiveBody, @"^[ \t]*handling[ \t]*=[ \t]*skip\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    pendingSkinTexIbHashes.Clear();
                    pendingSkinTexGroupConsumed = false;
                    if (Dx11IniSyntax.HasTopLevelHandlingSkip(effectiveBody))
                    {
                        ibWrapperHasUnconditionalSkipHashes.Add(hash);
                    }
                    if (Regex.IsMatch(effectiveBody, @"^[ \t]*drawindexed[ \t]*=[ \t]*auto\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    {
                        ibWrapperHasDrawAutoHashes.Add(hash);
                    }
                    else
                    {
                        var skipPt = new PureTexOverrideInfo(iniPath, sec.Name, effectiveBody, hash, IsSkipOnly: true);
                        skipOnlyOverrides.Add(skipPt);
                        pureTexSources[skipPt] = sec;
                    }
                }
                else if (Dx11ModFrontend.ExtractTopLevelFlagAssignments(effectiveBody).Count > 0)
                {
                    if (Dx11ModFrontend.HasCommandListSkinTextureRun(effectiveBody))
                    {
                        if (pendingSkinTexGroupConsumed)
                        {
                            pendingSkinTexIbHashes.Clear();
                            pendingSkinTexGroupConsumed = false;
                        }
                        pendingSkinTexIbHashes.Add(hash);
                    }
                    else
                    {
                        pendingSkinTexIbHashes.Clear();
                        pendingSkinTexGroupConsumed = false;
                    }
                    var flagPt = new PureTexOverrideInfo(iniPath, sec.Name, effectiveBody, hash, IsFlagOnly: true);
                    pureTexOverrides.Add(flagPt);
                    pureTexSources[flagPt] = sec;
                }
                else if (Dx11ModFrontend.HasCommandListSkinTextureRun(effectiveBody))
                {
                    if (pendingSkinTexGroupConsumed)
                    {
                        pendingSkinTexIbHashes.Clear();
                        pendingSkinTexGroupConsumed = false;
                    }
                    pendingSkinTexIbHashes.Add(hash);
                }
                else if (Regex.IsMatch(effectiveBody, @"^[ \t]*run[ \t]*=[ \t]*CommandList(?!\\(?:ZZMI|PB|SlotFix|RabbitFX|TTL|KatMatcapFX)\\)[A-Za-z0-9_.\-\\]+", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                         && !sec.Name.EndsWith("IB", StringComparison.OrdinalIgnoreCase)
                         && !sec.Name.EndsWith("Blend", StringComparison.OrdinalIgnoreCase)
                         && !sec.Name.EndsWith("Position", StringComparison.OrdinalIgnoreCase)
                         && !sec.Name.EndsWith("Texcoord", StringComparison.OrdinalIgnoreCase))
                {
                    // Cross-INI subpart texture/commandlist override omitting `match_first_index = 0`
                    // (e.g. `[TextureOverrideJanedoeSkinHairHairA]` calling `run = CommandListHair` from another INI).
                    pendingSkinTexIbHashes.Clear();
                    pendingSkinTexGroupConsumed = false;
                    var draw = new IbDrawInfo(iniPath, sec.Name, effectiveBody, hash, 0, null, null, vb1, false, []);
                    ibDraws.Add(draw);
                    ibDrawSources[draw] = [sec];
                }
            }
        }

        // Convert 0-byte empty .ib files and unconditionally-skipped drawless IB sections into IsNullIb skip overrides.
        for (var i = 0; i < ibDraws.Count; i++)
        {
            var d = ibDraws[i];
            if (d.IsNullIb) continue;

            if (!string.IsNullOrEmpty(d.IndexResource)
                && resourcesByKey.TryGetValue((d.SourceIni, d.IndexResource.ToLowerInvariant()), out var ibKvCheck)
                && ibKvCheck.TryGetValue("filename", out var ibRawCheck))
            {
                var ibVfsCheck = vfs.ResolvePath(Dx11IniSyntax.GetPosixParent(d.SourceIni), ibRawCheck);
                if (ibVfsCheck is not null && vfs.GetEntryLength(ibVfsCheck) == 0)
                {
                    var updated = d with { IndexResource = null, IsNullIb = true };
                    ReplaceDrawWithProvenance(ibDraws, i, updated, ibDrawSources);
                    continue;
                }
            }

            var hasIbAssignment = !string.IsNullOrEmpty(d.IndexResource)
                || Regex.IsMatch(d.Body, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (!hasIbAssignment) continue;

            if (!Dx11IniSyntax.HasTransitiveDrawCall(d.Body, callableSectionBodies)
                && !ibWrapperHasDrawAutoHashes.Contains(d.Dx11Hash)
                && (ibWrapperHasUnconditionalSkipHashes.Contains(d.Dx11Hash) || Dx11IniSyntax.HasTopLevelHandlingSkip(d.Body)))
            {
                var updated = d with { IndexResource = null, IsNullIb = true };
                ReplaceDrawWithProvenance(ibDraws, i, updated, ibDrawSources);
            }
        }

        var ibDrawHashes = ibDraws.Select(d => d.Dx11Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Dx11ModFrontend.PruneIbDrawHashesFromAssociatedSkinTextures(pureTexOverrides, ibDrawHashes, pureTexSources);
        foreach (var skipOv in skipOnlyOverrides)
        {
            if (!ibDrawHashes.Contains(skipOv.Dx11Hash))
            {
                pureTexOverrides.Add(skipOv);
            }
        }

        if (meg.AnyDx12)
        {
            var dx12Ir = new Dx11FrontendIr(
                HasActiveInis: true,
                AnyDx12: true,
                HasCustomHlsl: false,
                Blockers: ["已是 DX12 Mod"],
                Warnings: [],
                Inis: docs,
                VbGroups: vbGroups,
                TexcoordByHash: texcoordByHash,
                VlrByStem: vlrByStem,
                IbDraws: ibDraws,
                PureTexOverrides: pureTexOverrides,
                AllClassicTexByHash: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                AttachedClassicXxmiCount: 0,
                HasAnyZzmiTextureSlot: false,
                ResourcesByKey: resourcesByKey,
                ActiveFlagsToInject: [],
                ShapeKeyPipelines: new Dictionary<string, ShapeKeyPipeline>(StringComparer.OrdinalIgnoreCase),
                StrippedSectionNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                LiveMorphPipelines: new Dictionary<string, LiveMorphRetargetPipeline>(StringComparer.OrdinalIgnoreCase),
                TextureComputeShaders: new Dictionary<string, TextureComputeShaderInfo>(StringComparer.OrdinalIgnoreCase),
                IbWrapperHasDrawAutoHashes: ibWrapperHasDrawAutoHashes,
                IbWrapperHasUnconditionalSkipHashes: ibWrapperHasUnconditionalSkipHashes);

            return new V4SemanticAnalysisResult(
                dx12Ir,
                ibDrawSources,
                pureTexSources,
                vbGroupSources,
                sectionToDoc,
                presentSections,
                constantsSections,
                keySections,
                normalizedProbes);
        }

        // Keep sibling compute shaders sharing the exact same .hlsl file as a Present 2D UI GS text pipeline
        // (e.g. CustomShaderFormatText + CustomShaderDrawText in Text.hlsl) natively inside Present!
        if (uiTextGsVfsPaths.Count > 0)
        {
            foreach (var (csKey, csEntry) in customComputeShaders.ToList())
            {
                var csM = Regex.Match(csEntry.Body, @"^[ \t]*cs[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (!csM.Success) continue;
                var csVfs = vfs.ResolvePath(csEntry.BaseDir, csM.Groups[1].Value.Trim());
                if (csVfs is not null && uiTextGsVfsPaths.Contains(csVfs))
                {
                    uiOverlayShaders[csKey] = csEntry.Body;
                    customComputeShaders.Remove(csKey);
                }
            }
        }

        // Strip sibling compute shaders sharing the exact same .hlsl file as a Geometry-Shader text pipeline.
        if (gsShaderVfsPaths.Count > 0)
        {
            foreach (var (csKey, csEntry) in customComputeShaders.ToList())
            {
                var csM = Regex.Match(csEntry.Body, @"^[ \t]*cs[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (!csM.Success) continue;
                var csVfs = vfs.ResolvePath(csEntry.BaseDir, csM.Groups[1].Value.Trim());
                if (csVfs is not null && gsShaderVfsPaths.Contains(csVfs))
                {
                    gsStrippedShaders.Add(csKey);
                    customComputeShaders.Remove(csKey);
                }
            }
        }

        var shapeKeyPipelines = HlslDx12Shim.BuildShapeKeyPipelines(docs, shapeShaderSections, out var parsedShapeShaderNames);
        var liveMorphPipelines = HlslDx12Shim.BuildLiveMorphRetargetPipelines(vfs, docs, customComputeShaders, resourcesByKey, out var parsedLiveMorphNames);
        var parsedTextureComputeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (csKey, csEntry) in customComputeShaders)
        {
            if (parsedLiveMorphNames.Contains(csKey)) continue;
            if (HlslDx12Shim.TryClassifyTextureComputeShader(vfs, csEntry.IniPath, csEntry.BaseDir, csEntry.Name, csEntry.Body, out var texCsInfo))
            {
                textureComputeShaders[csKey] = texCsInfo!;
                parsedTextureComputeNames.Add(csKey);
            }
        }

        ComputeCallGraphReachabilityAst(meg.Documents, callableSectionNodes, out var reachableFromActive, out var reachableFromShaderOverride);
        var hasFileBacked3dMeshes = vbGroups.Any(vg =>
            (!string.IsNullOrEmpty(vg.PositionResource) && !string.IsNullOrEmpty(vg.BlendResource))
            || vg.Variants.Count > 0);

        var deadPostFxShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var strippedBonePhysicsShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (csKey, csEntry) in customComputeShaders)
        {
            if (parsedLiveMorphNames.Contains(csKey) || parsedTextureComputeNames.Contains(csKey))
            {
                continue;
            }

            var isShaderOverrideOnly = reachableFromShaderOverride.Contains(csKey) && !reachableFromActive.Contains(csKey);
            var isUnreachableMissingFile = hasFileBacked3dMeshes
                && !reachableFromActive.Contains(csKey)
                && HlslDx12Shim.HasMissingShaderFile(vfs, csEntry.BaseDir, csEntry.Body);
            if (isShaderOverrideOnly || isUnreachableMissingFile)
            {
                deadPostFxShaders.Add(csKey);
                continue;
            }

            if (hasFileBacked3dMeshes
                && HlslDx12Shim.TryClassifyBonePaletteModifierShader(vfs, docs, csEntry.BaseDir, csEntry.Name, csEntry.Body))
            {
                strippedBonePhysicsShaders.Add(csKey);
            }
        }

        var unconsumedShapeShaders = shapeShaderSections.Keys
            .Where(k => !parsedShapeShaderNames.Contains(k))
            .Concat(customComputeShaders.Keys.Where(k =>
                !parsedLiveMorphNames.Contains(k)
                && !parsedTextureComputeNames.Contains(k)
                && !deadPostFxShaders.Contains(k)
                && !strippedBonePhysicsShaders.Contains(k)))
            .ToList();
        if (unconsumedShapeShaders.Count > 0)
        {
            hasCustomHlsl = true;
            hlslNames.AddRange(unconsumedShapeShaders);
        }
        if (shapeKeyPipelines.Count > 0)
        {
            var skShaderLabels = parsedShapeShaderNames.Where(n => n.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase));
            warnings.Add($"已自动转换 DX11 形态键/循环动画着色器（{string.Join(", ", skShaderLabels)}）为 DX12 脏标记按需计算管线。");
        }
        if (liveMorphPipelines.Count > 0)
        {
            warnings.Add($"已自动转换 DX11 实时表情/形态重映射管线（{string.Join(", ", parsedLiveMorphNames)}）为 DX12 PreSkin 零拷贝原生计算管线。");
        }
        if (textureComputeShaders.Count > 0)
        {
            warnings.Add($"已自动转换 DX11 实时贴图烘焙/HSL 调色着色器（{string.Join(", ", textureComputeShaders.Keys)}）为 DX12 持久 RWTexture2D 按需计算管线。");
        }
        if (uiOverlayShaders.Count > 0)
        {
            warnings.Add($"已自动转换 DX11 2D 交互菜单（{string.Join(", ", uiOverlayShaders.Keys)}）为 DX12 原生 Present 叠加菜单。");
        }
        if (gsStrippedShaders.Count > 0)
        {
            warnings.Add($"已自动降级跳过 DX11 几何着色器动态文本管线（{string.Join(", ", gsStrippedShaders)}），保留完整 2D 图标/滑块/数字面板交互。");
        }
        if (deadPostFxShaders.Count > 0)
        {
            warnings.Add($"已自动剥离 DX11 专属后处理或缺失文件的未激活着色器段（{string.Join(", ", deadPostFxShaders)}），保留主体模型与材质管线。");
        }
        if (strippedBonePhysicsShaders.Count > 0)
        {
            warnings.Add($"已自动降级跳过 DX11 骨骼矩阵弹簧物理着色器（{string.Join(", ", strippedBonePhysicsShaders)}），保留完整服装模型、换装与交互菜单。");
        }

        var strippedSections = new HashSet<string>(parsedShapeShaderNames, StringComparer.OrdinalIgnoreCase);
        foreach (var lmName in parsedLiveMorphNames) strippedSections.Add(lmName);
        foreach (var gsName in gsStrippedShaders) strippedSections.Add(gsName);
        foreach (var deadName in deadPostFxShaders) strippedSections.Add(deadName);
        foreach (var physName in strippedBonePhysicsShaders) strippedSections.Add(physName);
        foreach (var lbsName in customLbsSkinShaders) strippedSections.Add(lbsName);
        foreach (var lbsCmd in customLbsStrippedCommandLists) strippedSections.Add(lbsCmd);
        if (strippedBonePhysicsShaders.Count > 0)
        {
            CollectBonePhysicsWrapperCommandListsAst(meg.Documents, strippedBonePhysicsShaders, strippedSections);
        }
        if (customLbsSkinShaders.Count > 0)
        {
            warnings.Add($"已自动识别并升级 DX11 自定义 LBS 蒙皮着色器（{string.Join(", ", customLbsSkinShaders)}）为原生 DX12 v3 PreSkin 管线。");
        }
        Dx11ModFrontend.CollectUnsupportedPresentCommandLists(docs, strippedSections, extraValidCallableSections);

        if (hasCustomHlsl)
        {
            blockers.Add($"包含自定义 HLSL 着色器（{string.Join(", ", hlslNames)}），需要人工/AI 适配 DX12 管线。");
        }

        // Fill missing texcoord resources and VertexLimitRaise hashes on VB groups via stem match, preserving AST provenance.
        for (var i = 0; i < vbGroups.Count; i++)
        {
            var vg = vbGroups[i];
            var stem = Dx11IniSyntax.ExtractMeshStem(vg.SectionName);
            if (!string.IsNullOrEmpty(stem))
            {
                var updated = vg;
                if (texcoordByStem.TryGetValue(stem, out var tc) && tc.Ini == vg.SourceIni)
                {
                    updated = updated with
                    {
                        TexcoordResource = string.IsNullOrEmpty(updated.TexcoordResource) ? tc.Res : updated.TexcoordResource,
                        TexcoordSectionBody = string.IsNullOrEmpty(updated.TexcoordSectionBody) ? tc.Body : updated.TexcoordSectionBody,
                        TexcoordDx11Hash = tc.Hash
                    };
                }

                if (vlrByStem.TryGetValue((vg.SourceIni, stem.ToLowerInvariant()), out var vlrHash))
                {
                    updated = updated with { VlrDx11Hash = vlrHash };
                }

                if (!ReferenceEquals(updated, vg))
                {
                    if (vbGroupSources.Remove(vg, out var originSec))
                    {
                        vbGroupSources[updated] = originSec;
                    }
                    vbGroups[i] = updated;
                }
            }
        }

        // Snapshot all `this =` texture-hash sections BEFORE AttachClassicXxmiSiblingTextures consumes named siblings!
        var allClassicTexByHash = pureTexOverrides
            .Where(p => !p.IsSkipOnly
                        && !p.IsFlagOnly
                        && !Dx11IniSyntax.IsPureNullTextureHideBody(p.Body)
                        && Regex.IsMatch(p.Body, @"^[ \t]*this[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            .GroupBy(p => p.Dx11Hash, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Body, StringComparer.OrdinalIgnoreCase);

        var attachedClassicXxmiCount = Dx11ModFrontend.AttachClassicXxmiSiblingTextures(ibDraws, pureTexOverrides);

        CoalesceSplitSameRangeIbDrawsWithProvenance(ibDraws, callableSectionBodies, ibDrawSources);

        // Do not globally hoist per-form/per-part/transient state flags (e.g. `$whiteActive`, `$ult_active`)
        // that are tested inside draw/texture conditionals, negated (`== 0`) in `[Key*]`/`[Present]`,
        // tracked on the RHS in `[Present]`, or exclusively written by stateful `FlagOnly` triggers.
        Dx11ModFrontend.FilterHoistableActiveFlags(allActiveFlags, docs, vbGroups, ibDraws, pureTexOverrides);

        var frontend = new Dx11FrontendIr(
            HasActiveInis: true,
            AnyDx12: false,
            HasCustomHlsl: hasCustomHlsl,
            Blockers: blockers,
            Warnings: warnings,
            Inis: docs,
            VbGroups: vbGroups,
            TexcoordByHash: texcoordByHash,
            VlrByStem: vlrByStem,
            IbDraws: ibDraws,
            PureTexOverrides: pureTexOverrides,
            AllClassicTexByHash: allClassicTexByHash,
            AttachedClassicXxmiCount: attachedClassicXxmiCount,
            HasAnyZzmiTextureSlot: hasAnyZzmiTextureSlot,
            ResourcesByKey: resourcesByKey,
            ActiveFlagsToInject: allActiveFlags.ToList(),
            ShapeKeyPipelines: shapeKeyPipelines,
            StrippedSectionNames: strippedSections,
            LiveMorphPipelines: liveMorphPipelines,
            TextureComputeShaders: textureComputeShaders,
            IbWrapperHasDrawAutoHashes: ibWrapperHasDrawAutoHashes,
            IbWrapperHasUnconditionalSkipHashes: ibWrapperHasUnconditionalSkipHashes);

        return new V4SemanticAnalysisResult(
            frontend,
            ibDrawSources,
            pureTexSources,
            vbGroupSources,
            sectionToDoc,
            presentSections,
            constantsSections,
            keySections,
            normalizedProbes);
    }

    /// <summary>
    /// Strips <c>match_first_index</c>, <c>match_index_count</c>, and <c>match_priority</c> from passive cross-character
    /// presence probes (sections with no <c>ib</c>, no <c>vb*</c>, no <c>handling = skip</c>, no textures, and no draw calls)
    /// so they classify as <c>IsFlagOnly</c> rather than unmatched 3D meshes.
    /// Must run before building any <see cref="IniSectionNode"/> provenance maps.
    /// </summary>
    internal static HashSet<IniSectionNode> NormalizePassiveFlagProbes(ModExecutionGraph meg)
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

        var modifiedCoords = new HashSet<(string SourcePath, string SectionName, int StartLine)>();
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
                    modifiedCoords.Add((doc.SourcePath, sec.Name, sec.StartLine));
                }
            }
        }

        var result = new HashSet<IniSectionNode>(ReferenceEqualityComparer.Instance);
        if (modifiedCoords.Count > 0)
        {
            foreach (var doc in meg.Documents)
            {
                foreach (var sec in doc.Sections)
                {
                    if (modifiedCoords.Contains((doc.SourcePath, sec.Name, sec.StartLine)))
                    {
                        result.Add(sec);
                    }
                }
            }
        }
        return result;
    }

    private static void ReplaceDrawWithProvenance(
        List<IbDrawInfo> ibDraws,
        int index,
        IbDrawInfo updated,
        Dictionary<IbDrawInfo, IReadOnlyList<IniSectionNode>> ibDrawSources)
    {
        var old = ibDraws[index];
        if (ibDrawSources.Remove(old, out var sources))
        {
            ibDrawSources[updated] = sources;
        }
        ibDraws[index] = updated;
    }

    private static Dictionary<string, string> ExtractAssignments(IniSectionNode section)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var topLevelKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(IReadOnlyList<IniStmtNode> stmts, int depth)
        {
            foreach (var stmt in stmts)
            {
                if (stmt is IniIfChainStmt ic)
                {
                    foreach (var br in ic.Branches)
                    {
                        Visit(br.Body, depth + 1);
                    }
                    continue;
                }

                if (stmt is not IniAssignmentStmt a || a.Phase != IniStmtPhase.Normal)
                {
                    continue;
                }

                var key = a.LeftTarget.Trim();
                if (!AssignableKeyRegex.IsMatch(key))
                {
                    continue;
                }

                var val = a.RightRawValue.Trim();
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
        }

        Visit(section.Statements, depth: 0);
        return map;
    }

    private static bool HasTopLevelAssignmentAst(IReadOnlyList<IniStmtNode> stmts, string key) =>
        stmts.OfType<IniAssignmentStmt>().Any(a => a.LeftTarget.Trim().Equals(key, StringComparison.OrdinalIgnoreCase));

    private static bool ContainsZzmiTextureSlotAst(IReadOnlyList<IniStmtNode> stmts) =>
        EnumerateAllStatements(stmts)
            .OfType<IniAssignmentStmt>()
            .Any(a => ZzmiSlotTargetRegex.IsMatch(a.LeftTarget.Trim()));

    private static void CollectActiveFlagAssignments(IReadOnlyList<IniStmtNode> stmts, HashSet<string> activeFlags)
    {
        foreach (var a in EnumerateAllStatements(stmts).OfType<IniAssignmentStmt>())
        {
            var lhs = a.LeftTarget.Trim();
            if (ActiveFlagNameRegex.IsMatch(lhs) && PositiveIntPrefixRegex.IsMatch(a.RightRawValue.Trim()))
            {
                activeFlags.Add(lhs);
            }
        }
    }

    private static List<(int Slot, string ResourceName)> ExtractTopLevelPsTextureBindings(string body)
    {
        var result = new List<(int, string)>();
        var seenSlots = new HashSet<int>();
        var depth = 0;
        foreach (var raw in body.Split(['\r', '\n']))
        {
            var trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;
            if (Regex.IsMatch(trimmed, @"^if\b", RegexOptions.IgnoreCase)) { depth++; continue; }
            if (Regex.IsMatch(trimmed, @"^endif\b", RegexOptions.IgnoreCase)) { if (depth > 0) depth--; continue; }
            if (depth > 0) continue;

            var zm = Dx11IniSyntax.ZzmiSlotRegex.Match(raw);
            if (zm.Success)
            {
                var kind = zm.Groups[2].Value.ToLowerInvariant();
                var slot = kind switch
                {
                    "diffuse" => 3,
                    "normalmap" => 4,
                    "lightmap" => 5,
                    "materialmap" => 6,
                    _ => -1
                };
                var resName = zm.Groups[3].Value.Trim();
                if (slot >= 3 && !string.IsNullOrWhiteSpace(resName) && seenSlots.Add(slot))
                {
                    result.Add((slot, resName));
                }
                continue;
            }

            var m = Regex.Match(trimmed, @"^ps-t(\d+)\s*=\s*(?:ref\s+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            var psSlot = int.Parse(m.Groups[1].Value);
            var psResName = m.Groups[2].Value.Trim();
            if (psSlot is >= 3 and <= 7 && !string.IsNullOrWhiteSpace(psResName) && seenSlots.Add(psSlot))
            {
                result.Add((psSlot, psResName));
            }
        }
        return result;
    }

    private static List<string> ExtractSo0AliasResources(string body)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(body, @"^[ \t]*(Resource[^\s=]+)[ \t]*=[ \t]*(?:ref|copy)[ \t]+so0\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            var name = m.Groups[1].Value.Trim();
            if (seen.Add(name))
            {
                list.Add(name);
            }
        }
        return list;
    }

    private static void ComputeCallGraphReachabilityAst(
        IReadOnlyList<IniDocumentNode> docs,
        IReadOnlyDictionary<string, IniSectionNode> callableSectionNodes,
        out HashSet<string> reachableFromActive,
        out HashSet<string> reachableFromShaderOverride)
    {
        reachableFromActive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        reachableFromShaderOverride = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void Propagate(
            IEnumerable<IniSectionNode> roots,
            IReadOnlyDictionary<string, IniSectionNode> callables,
            HashSet<string> visited)
        {
            var queue = new Queue<string>();
            var direct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in roots)
            {
                direct.Clear();
                ModExecutionGraph.CollectRunTargets(root.Statements, direct);
                foreach (var tgt in direct)
                {
                    if (visited.Add(tgt))
                    {
                        queue.Enqueue(tgt);
                    }
                }
            }

            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                if (!callables.TryGetValue(cur, out var node)) continue;
                direct.Clear();
                ModExecutionGraph.CollectRunTargets(node.Statements, direct);
                foreach (var tgt in direct)
                {
                    if (visited.Add(tgt))
                    {
                        queue.Enqueue(tgt);
                    }
                }
            }
        }

        var activeRoots = new List<IniSectionNode>();
        var shaderOverrideRoots = new List<IniSectionNode>();
        foreach (var doc in docs)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind is IniSectionKind.Present or IniSectionKind.Key or IniSectionKind.Preset or IniSectionKind.TextureOverride)
                {
                    activeRoots.Add(sec);
                }
                else if (sec.Kind == IniSectionKind.ShaderOverride)
                {
                    shaderOverrideRoots.Add(sec);
                }
            }
        }

        Propagate(activeRoots, callableSectionNodes, reachableFromActive);
        Propagate(shaderOverrideRoots, callableSectionNodes, reachableFromShaderOverride);
    }

    private static void CollectBonePhysicsWrapperCommandListsAst(
        IReadOnlyList<IniDocumentNode> docs,
        HashSet<string> strippedBonePhysicsShaders,
        HashSet<string> strippedOut)
    {
        foreach (var doc in docs)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind != IniSectionKind.CommandList || strippedOut.Contains(sec.Name))
                {
                    continue;
                }

                var hasDrawOrTex = EnumerateAllStatements(sec.Statements).Any(s =>
                    s is IniDrawStmt
                    || (s is IniAssignmentStmt a
                        && (a.LeftTarget.Trim().StartsWith("ps-t", StringComparison.OrdinalIgnoreCase)
                            || a.LeftTarget.Trim().StartsWith(@"Resource\ZZMI\", StringComparison.OrdinalIgnoreCase))));
                if (hasDrawOrTex)
                {
                    continue;
                }

                var runTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                ModExecutionGraph.CollectRunTargets(sec.Statements, runTargets);
                if (runTargets.Count > 0 && runTargets.All(strippedBonePhysicsShaders.Contains))
                {
                    strippedOut.Add(sec.Name);
                }
            }
        }
    }

    private static void CoalesceSplitSameRangeIbDrawsWithProvenance(
        List<IbDrawInfo> ibDraws,
        Dictionary<string, string> callableSectionBodies,
        Dictionary<IbDrawInfo, IReadOnlyList<IniSectionNode>> ibDrawSources)
    {
        if (ibDraws.Count < 2) return;

        bool IsPureSetupOverride(IbDrawInfo d) =>
            !d.IsNullIb
            && string.IsNullOrEmpty(d.IndexResource)
            && !Regex.IsMatch(d.Body, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase)
            && !Dx11IniSyntax.HasTransitiveDrawCall(d.Body, callableSectionBodies);

        static List<IniSectionNode> MergeSources(
            IEnumerable<IbDrawInfo> draws,
            IReadOnlyDictionary<IbDrawInfo, IReadOnlyList<IniSectionNode>> map)
        {
            var merged = new List<IniSectionNode>();
            foreach (var d in draws)
            {
                if (!map.TryGetValue(d, out var list)) continue;
                foreach (var sec in list)
                {
                    if (!merged.Any(existing => ReferenceEquals(existing, sec)))
                    {
                        merged.Add(sec);
                    }
                }
            }
            return merged;
        }

        var indicesToRemove = new HashSet<int>();
        var groups = ibDraws
            .Select((draw, idx) => (draw, idx))
            .GroupBy(x => (Hash: x.draw.Dx11Hash.ToLowerInvariant(), x.draw.FirstIndex))
            .Where(g => g.Count() >= 2)
            .ToList();

        foreach (var grp in groups)
        {
            var setups = grp.Where(x => IsPureSetupOverride(x.draw)).ToList();
            var primaries = grp.Where(x => !IsPureSetupOverride(x.draw)).ToList();
            if (setups.Count == 0) continue;

            if (primaries.Count == 1 && !primaries[0].draw.IsNullIb)
            {
                var prim = primaries[0];
                var compatibleSetups = setups
                    .Where(s => !s.draw.IndexCount.HasValue || !prim.draw.IndexCount.HasValue || s.draw.IndexCount == prim.draw.IndexCount)
                    .ToList();
                if (compatibleSetups.Count == 0) continue;

                var orderedParts = compatibleSetups.Concat([prim]).OrderBy(x => x.idx).ToList();
                var mergedBody = string.Join("\n", orderedParts.Select(x => x.draw.Body));
                var mergedSiblings = new List<(string SlotKind, string Body, string? Dx11TexHash)>();
                foreach (var x in orderedParts)
                {
                    if (x.draw.SiblingTextures is { Count: > 0 })
                    {
                        mergedSiblings.AddRange(x.draw.SiblingTextures);
                    }
                }
                var mergedVb1 = prim.draw.InlineVb1Texcoord
                    ?? compatibleSetups.Select(s => s.draw.InlineVb1Texcoord).FirstOrDefault(v => !string.IsNullOrEmpty(v));
                var mergedCount = prim.draw.IndexCount
                    ?? compatibleSetups.Select(s => s.draw.IndexCount).FirstOrDefault(c => c.HasValue);

                var mergedSources = MergeSources(orderedParts.Select(x => x.draw), ibDrawSources);
                var updated = prim.draw with
                {
                    Body = mergedBody,
                    IndexCount = mergedCount,
                    InlineVb1Texcoord = mergedVb1,
                    SiblingTextures = mergedSiblings
                };
                ibDrawSources[updated] = mergedSources;
                ibDraws[prim.idx] = updated;
                foreach (var s in compatibleSetups)
                {
                    indicesToRemove.Add(s.idx);
                }
            }
            else if (primaries.Count == 0 && setups.Count >= 2)
            {
                var orderedSetups = setups.OrderBy(x => x.idx).ToList();
                var distinctCounts = orderedSetups.Where(s => s.draw.IndexCount.HasValue).Select(s => s.draw.IndexCount!.Value).Distinct().ToList();
                if (distinctCounts.Count > 1) continue;

                var anchor = orderedSetups[0];
                var mergedBody = string.Join("\n", orderedSetups.Select(x => x.draw.Body));
                var mergedSiblings = new List<(string SlotKind, string Body, string? Dx11TexHash)>();
                foreach (var x in orderedSetups)
                {
                    if (x.draw.SiblingTextures is { Count: > 0 })
                    {
                        mergedSiblings.AddRange(x.draw.SiblingTextures);
                    }
                }
                var mergedVb1 = orderedSetups.Select(s => s.draw.InlineVb1Texcoord).FirstOrDefault(v => !string.IsNullOrEmpty(v));
                int? mergedCount = distinctCounts.Count == 1 ? distinctCounts[0] : null;

                var mergedSources = MergeSources(orderedSetups.Select(x => x.draw), ibDrawSources);
                var updated = anchor.draw with
                {
                    Body = mergedBody,
                    IndexCount = mergedCount,
                    InlineVb1Texcoord = mergedVb1,
                    SiblingTextures = mergedSiblings
                };
                ibDrawSources[updated] = mergedSources;
                ibDraws[anchor.idx] = updated;
                foreach (var s in orderedSetups.Skip(1))
                {
                    indicesToRemove.Add(s.idx);
                }
            }
        }

        if (indicesToRemove.Count > 0)
        {
            for (var i = ibDraws.Count - 1; i >= 0; i--)
            {
                if (indicesToRemove.Contains(i))
                {
                    ibDraws.RemoveAt(i);
                }
            }
        }
    }

    internal static IEnumerable<IniStmtNode> EnumerateAllStatements(IReadOnlyList<IniStmtNode> stmts)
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
