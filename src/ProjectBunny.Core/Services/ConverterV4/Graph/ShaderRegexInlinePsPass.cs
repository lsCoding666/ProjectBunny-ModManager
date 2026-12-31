using System.Text;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Contracts;
using ProjectBunny.Core.Services.ConverterV4.Reflection;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Graph Pass (Phase 3): Lifts real-time DX11 <c>[ShaderRegex*]</c> Toon/Rim/O2W/Outline injections
/// referencing high-slot 2D textures (<c>t70..t119</c>) into precompiled SM6 <c>ps_6_0</c> DXIL helper stages
/// and <c>PB_DXIL_INLINE_V2</c> <c>.dxilp</c> manifests for the DX12 runtime inline epilogue compiler.
/// Preserves original <c>ps-t70..t119</c> and <c>IniParams</c> bindings without creating <c>RWTexture2D</c> bake resources.
/// Runs BEFORE <see cref="ShaderRegexAlbedoBakePass"/>; any declined group automatically falls back to bake.
/// </summary>
internal static class ShaderRegexInlinePsPass
{
    private const int MinAuxSlot = 70;
    private const int MaxAuxSlot = 119;
    private const int MaxAuxSrvCount = 16;

    private static readonly Regex PsTexSlotRegex = new(
        @"^ps-t(?<slot>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex IniParamTargetRegex = new(
        @"^[xyzw](?<slot>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed class InlineGroupBundle
    {
        public required HashSet<int> SlotSet { get; init; }
        public required List<MatchedShaderRegexIntent> ToonVariants { get; init; }
        public List<MatchedShaderRegexIntent> RimVariants { get; } = [];
        public List<MatchedShaderRegexIntent> O2WVariants { get; } = [];
        public List<MatchedShaderRegexIntent> OutlineVariants { get; } = [];
    }

    public static void Apply(ModExecutionGraph meg)
    {
        if (!meg.HasActiveInis || meg.AnyDx12 || !DxcCompilerInterop.IsAvailable)
        {
            return;
        }

        var toonCandidates = meg.ShaderRegexIntents
            .Where(i => i.Kind == ShaderRegexIntentKind.AlbedoSurfaceBakeInjection
                        && !meg.LiftedInlineRegexNames.Contains(i.BaseSectionName)
                        && !meg.LiftedAlbedoRegexNames.Contains(i.BaseSectionName))
            .Where(i =>
            {
                var texSlots = GetDeclaredTex2DSlots(i);
                return texSlots.Count > 0 && texSlots.All(s => s is >= MinAuxSlot and <= MaxAuxSlot);
            })
            .ToList();

        if (toonCandidates.Count == 0)
        {
            return;
        }

        // Group Toon register-allocation variants sharing the exact same high-slot 2D texture set.
        var bundles = toonCandidates
            .GroupBy(i => string.Join(",", GetDeclaredTex2DSlots(i)))
            .Where(g => !string.IsNullOrEmpty(g.Key))
            .OrderByDescending(g => g.First().DeclaredHighSrvSlots.Count)
            .Select(g => new InlineGroupBundle
            {
                SlotSet = new HashSet<int>(GetDeclaredTex2DSlots(g.First())),
                ToonVariants = g.OrderByDescending(m => string.Equals(m.AlbedoWriteSwizzle, "xyz", StringComparison.OrdinalIgnoreCase))
                                .ThenBy(m => m.BaseSectionName, StringComparer.OrdinalIgnoreCase)
                                .ToList()
            })
            .ToList();

        // Merge companion Rim / O2W / Outline variants into the smallest superset parent Toon group.
        var companions = meg.ShaderRegexIntents
            .Where(i => i.Kind is ShaderRegexIntentKind.RimLightInlineInjection
                               or ShaderRegexIntentKind.MrtO2WInlineInjection
                               or ShaderRegexIntentKind.OutlineInlineInjection)
            .ToList();

        foreach (var comp in companions)
        {
            var cSlots = GetDeclaredTex2DSlots(comp);
            if (cSlots.Count == 0 || cSlots.Any(s => s is < MinAuxSlot or > MaxAuxSlot))
            {
                continue;
            }
            var parent = bundles
                .Where(b => cSlots.All(b.SlotSet.Contains))
                .OrderBy(b => b.SlotSet.Count)
                .FirstOrDefault();
            if (parent is null) continue;

            switch (comp.Kind)
            {
                case ShaderRegexIntentKind.RimLightInlineInjection:
                    parent.RimVariants.Add(comp);
                    break;
                case ShaderRegexIntentKind.MrtO2WInlineInjection:
                    parent.O2WVariants.Add(comp);
                    break;
                case ShaderRegexIntentKind.OutlineInlineInjection:
                    parent.OutlineVariants.Add(comp);
                    break;
            }
        }

        var groupIndex = 0;
        foreach (var bundle in bundles)
        {
            var canonicalToon = bundle.ToonVariants.First();
            var canonicalRim = bundle.RimVariants
                .OrderByDescending(r => string.Equals(r.PrimaryTargetSwizzle, "xyz", StringComparison.OrdinalIgnoreCase))
                .ThenBy(r => r.BaseSectionName, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            var canonicalO2W = bundle.O2WVariants
                .OrderBy(o => o.BaseSectionName, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            var canonicalOutline = bundle.OutlineVariants
                .OrderBy(o => o.BaseSectionName, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            // Attempt lifting main stages (preferring deduplicated canonical variants).
            var mainLift = DxbcAsmToHlslLifter.TryLiftToInlinePsStages(canonicalToon, canonicalRim, canonicalO2W);
            if (!mainLift.Succeeded || mainLift.Stages.Count == 0)
            {
                // Retry with remaining Toon variants if the first had an unsupported swizzle.
                foreach (var alt in bundle.ToonVariants.Skip(1))
                {
                    var retry = DxbcAsmToHlslLifter.TryLiftToInlinePsStages(alt, canonicalRim, canonicalO2W);
                    if (retry.Succeeded && retry.Stages.Count > 0)
                    {
                        canonicalToon = alt;
                        mainLift = retry;
                        break;
                    }
                }
            }

            if (!mainLift.Succeeded || mainLift.Stages.Count == 0 || mainLift.GroupAuxTexSlots.Count > MaxAuxSrvCount)
            {
                meg.Diagnostics.AddInfo(
                    "V4_INLINE_PS_FALLBACK_TO_BAKE",
                    nameof(ShaderRegexInlinePsPass),
                    canonicalToon.BaseSectionName,
                    $"[{canonicalToon.BaseSectionName}] 未能走 PB_DXIL_INLINE_V2 实时内联管线（{mainLift.FailureReason ?? "aux slot count > 16"}），将自动回退至离屏 Compute 烘焙。");
                continue;
            }

            // Compile every main stage to SM6 ps_6_0 DXIL.
            var mainArtifacts = new List<(string StageName, string RelPath, string FileName, byte[] Bytecode, bool Signed)>();
            var mainCompileFailed = false;
            var groupTag = groupIndex.ToString();
            foreach (var stage in mainLift.Stages)
            {
                var blobFile = $"pb_inl_{groupTag}_{stage.StageName}.dxil";
                var blobRel = $"shaders/{blobFile}";
                var hlslBytes = new UTF8Encoding(false).GetBytes(stage.HlslSource);
                var compiled = DxcCompilerInterop.CompileToSm6(hlslBytes, $"pb_inl_{groupTag}_{stage.StageName}.hlsl", HlslStageKind.Pixel, "main");
                if (!compiled.Succeeded || compiled.DxilBytecode is not { Length: > 0 })
                {
                    meg.Diagnostics.AddInfo(
                        "V4_INLINE_PS_COMPILE_FALLBACK",
                        nameof(ShaderRegexInlinePsPass),
                        canonicalToon.BaseSectionName,
                        $"[{canonicalToon.BaseSectionName}] 阶段 {stage.StageName} 未能通过 DXC ps_6_0 编译（{compiled.Diagnostics}），将回退至离屏 Compute 烘焙。");
                    mainCompileFailed = true;
                    break;
                }
                mainArtifacts.Add((stage.StageName, blobRel, blobFile, compiled.DxilBytecode, compiled.SignedDxil));
            }
            if (mainCompileFailed)
            {
                continue;
            }

            // Optionally lift & compile outline_main stage into its own PB_DXIL_INLINE_V2 manifest.
            (string ManifestRel, string ManifestText, string BlobRel, byte[] BlobBytes, bool BlobSigned, IReadOnlyList<int> AuxSlots)? outlinePackage = null;
            if (canonicalOutline is not null)
            {
                var outlineLift = DxbcAsmToHlslLifter.TryLiftOutlineInlineStage(canonicalOutline);
                if (outlineLift.Succeeded && outlineLift.Stages.Count == 1)
                {
                    var outStage = outlineLift.Stages[0];
                    var outBlobFile = $"pb_inl_{groupTag}_outline_main.dxil";
                    var outBlobRel = $"shaders/{outBlobFile}";
                    var outHlslBytes = new UTF8Encoding(false).GetBytes(outStage.HlslSource);
                    var outCompiled = DxcCompilerInterop.CompileToSm6(outHlslBytes, $"pb_inl_{groupTag}_outline_main.hlsl", HlslStageKind.Pixel, "main");
                    if (outCompiled.Succeeded && outCompiled.DxilBytecode is { Length: > 0 })
                    {
                        var outManifestRel = $"shaders/pb_inline_outline_{groupTag}.dxilp";
                        var outManifestText = BuildOutlineManifest(outlineLift.UsesIniParams, outlineLift.GroupAuxTexSlots.Count, outBlobFile);
                        outlinePackage = (outManifestRel, outManifestText, outBlobRel, outCompiled.DxilBytecode, outCompiled.SignedDxil, outlineLift.GroupAuxTexSlots);
                    }
                    else
                    {
                        meg.Diagnostics.AddWarning(
                            "V4_INLINE_PS_OUTLINE_COMPILE_FAILED",
                            nameof(ShaderRegexInlinePsPass),
                            canonicalOutline.BaseSectionName,
                            $"[V4 内联描边阶段降级] [{canonicalOutline.BaseSectionName}] 未能通过 DXC ps_6_0 编译（{outCompiled.Diagnostics}），主色 Pass 仍正常内联。");
                    }
                }
            }

            // Build combined slot set used to discover active draw sites & retain high-slot textures.
            var activeSlotSet = new HashSet<int>(mainLift.GroupAuxTexSlots);
            if (outlinePackage is not null)
            {
                activeSlotSet.UnionWith(outlinePackage.Value.AuxSlots);
            }
            foreach (var s in bundle.SlotSet) activeSlotSet.Add(s);

            var (setupCmds, clearCmds) = ClassifyHighSlotCommandLists(meg, activeSlotSet);
            if (setupCmds.Count == 0 && !AnySectionWritesHighSlotDirectly(meg, activeSlotSet))
            {
                continue;
            }

            var mainManifestRel = $"shaders/pb_inline_main_{groupTag}.dxilp";
            var mainManifestText = BuildMainManifest(
                mainLift.UsesIniParams,
                mainLift.GroupAuxTexSlots.Count,
                mainLift.CarryFloat4Count,
                mainArtifacts.Select(a => (a.StageName, a.FileName)).ToList());

            var emittedCsByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var newlyEmittedCs = new List<IniSectionNode>();
            var mainAuxCsv = mainLift.GroupAuxTexSlots.Count > 0
                ? string.Join(", ", mainLift.GroupAuxTexSlots)
                : null;
            var outlineAuxCsv = outlinePackage is not null && outlinePackage.Value.AuxSlots.Count > 0
                ? string.Join(", ", outlinePackage.Value.AuxSlots)
                : null;

            var modifiedAnyDraw = false;
            var updatedDocs = new List<IniDocumentNode>(meg.Documents.Count);
            foreach (var doc in meg.Documents)
            {
                var docChanged = false;
                var newSecs = new List<IniSectionNode>(doc.Sections.Count);
                foreach (var sec in doc.Sections)
                {
                    if (sec.Kind is not (IniSectionKind.TextureOverride or IniSectionKind.CommandList)
                        || setupCmds.Contains(sec.Name)
                        || clearCmds.Contains(sec.Name))
                    {
                        newSecs.Add(sec);
                        continue;
                    }

                    if (!StatementsTouchHighSlots(sec.Statements, activeSlotSet, setupCmds, clearCmds))
                    {
                        newSecs.Add(sec);
                        continue;
                    }

                    var rewritten = RewriteConsumerDrawsForInline(
                        sec.Statements,
                        groupTag,
                        mainManifestRel,
                        mainAuxCsv,
                        outlinePackage?.ManifestRel,
                        outlineAuxCsv,
                        activeSlotSet,
                        setupCmds,
                        clearCmds,
                        inheritedHighActive: false,
                        emittedCsByKey,
                        newlyEmittedCs,
                        out var secChanged);

                    if (secChanged)
                    {
                        modifiedAnyDraw = true;
                        docChanged = true;
                        newSecs.Add(sec with { Statements = rewritten });
                    }
                    else
                    {
                        newSecs.Add(sec);
                    }
                }
                updatedDocs.Add(docChanged ? doc with { Sections = newSecs } : doc);
            }

            if (!modifiedAnyDraw || newlyEmittedCs.Count == 0)
            {
                continue;
            }

            meg.UpdateDocuments(updatedDocs);
            meg.EmittedInlinePsShaderSections.AddRange(newlyEmittedCs);

            // Register .dxilp manifests and compiled .dxil stage blobs.
            meg.RegisterPrecompiledArtifact(
                mainManifestRel,
                new UTF8Encoding(false).GetBytes(mainManifestText),
                signed: false);
            foreach (var art in mainArtifacts)
            {
                meg.RegisterPrecompiledArtifact(art.RelPath, art.Bytecode, art.Signed);
            }
            if (outlinePackage is { } op)
            {
                meg.RegisterPrecompiledArtifact(
                    op.ManifestRel,
                    new UTF8Encoding(false).GetBytes(op.ManifestText),
                    signed: false);
                meg.RegisterPrecompiledArtifact(op.BlobRel, op.BlobBytes, op.BlobSigned);
            }

            // Retain all high-slot ps-t70..t119 bindings and referenced texture resources.
            foreach (var sl in activeSlotSet)
            {
                meg.RetainedInlineAuxPsSlots.Add(sl);
            }
            RetainAllResourcesInHighSlotBindings(meg, activeSlotSet, setupCmds);

            // Record ALL handled & deduplicated variants so AlbedoBakePass skips them and Pruner strips raw DXBC cleanly.
            foreach (var v in bundle.ToonVariants) meg.LiftedInlineRegexNames.Add(v.BaseSectionName);
            foreach (var v in bundle.RimVariants) meg.LiftedInlineRegexNames.Add(v.BaseSectionName);
            foreach (var v in bundle.O2WVariants) meg.LiftedInlineRegexNames.Add(v.BaseSectionName);
            if (outlinePackage is not null)
            {
                foreach (var v in bundle.OutlineVariants) meg.LiftedInlineRegexNames.Add(v.BaseSectionName);
            }

            meg.Diagnostics.AddInfo(
                "V4_INLINE_PS_LIFTED",
                nameof(ShaderRegexInlinePsPass),
                canonicalToon.BaseSectionName,
                $"已将 DX11 ShaderRegex [{canonicalToon.BaseSectionName}] 及其 {bundle.ToonVariants.Count + bundle.RimVariants.Count + bundle.O2WVariants.Count + (outlinePackage is not null ? bundle.OutlineVariants.Count : 0)} 个关联变体编译为实时 PB_DXIL_INLINE_V2 管线（{mainManifestRel}，{mainArtifacts.Count} 个主色阶段，{mainLift.GroupAuxTexSlots.Count} 张 Aux 贴图，{mainLift.CarryFloat4Count} 个 Carry{(outlinePackage is not null ? "，含描边内联" : string.Empty)}）。");

            groupIndex++;
        }
    }

    private static string BuildMainManifest(
        bool usesIniParams,
        int auxSrvCount,
        int carryFloat4Count,
        IReadOnlyList<(string StageName, string BlobFileName)> stages)
    {
        var sb = new StringBuilder();
        sb.AppendLine("; PB_DXIL_INLINE_V2");
        sb.AppendLine($"uses_iniparams_buffer = {(usesIniParams ? 1 : 0)}");
        sb.AppendLine($"aux_srv_count = {auxSrvCount}");
        sb.AppendLine($"carry_float4_count = {carryFloat4Count}");
        foreach (var (stageName, blobFile) in stages)
        {
            var optionalSuffix = stageName == "toon_albedo" ? string.Empty : ", optional=1";
            sb.AppendLine($"stage = {stageName}, blob={blobFile}{optionalSuffix}");
        }
        return sb.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static string BuildOutlineManifest(
        bool usesIniParams,
        int auxSrvCount,
        string blobFileName)
    {
        var sb = new StringBuilder();
        sb.AppendLine("; PB_DXIL_INLINE_V2");
        sb.AppendLine($"uses_iniparams_buffer = {(usesIniParams ? 1 : 0)}");
        sb.AppendLine($"aux_srv_count = {auxSrvCount}");
        sb.AppendLine("carry_float4_count = 0");
        sb.AppendLine($"stage = outline_main, blob={blobFileName}");
        return sb.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static List<IniStmtNode> RewriteConsumerDrawsForInline(
        IReadOnlyList<IniStmtNode> stmts,
        string groupTag,
        string mainManifestRel,
        string? mainAuxCsv,
        string? outlineManifestRel,
        string? outlineAuxCsv,
        HashSet<int> activeSlotSet,
        HashSet<string> setupCmds,
        HashSet<string> clearCmds,
        bool inheritedHighActive,
        Dictionary<string, string> emittedCsByKey,
        List<IniSectionNode> newlyEmittedCs,
        out bool changed)
    {
        changed = false;
        var outStmts = new List<IniStmtNode>(stmts.Count);
        var highActive = inheritedHighActive;

        string GetOrCreateInlineCustomShader(string kindTag, string manifestRel, string? auxCsv, IniDrawStmt drawStmt)
        {
            var drawArgs = (drawStmt.ArgumentsRaw ?? string.Empty).Trim();
            var drawCmd = string.IsNullOrWhiteSpace(drawStmt.DrawCommand) ? "drawindexed" : drawStmt.DrawCommand.Trim().ToLowerInvariant();
            var key = $"{groupTag}|{kindTag}|{manifestRel}|{auxCsv ?? string.Empty}|{drawCmd}={drawArgs}";
            if (emittedCsByKey.TryGetValue(key, out var existingName))
            {
                return existingName;
            }

            var csId = emittedCsByKey.Count;
            var csName = $"CustomShader_PbInline{kindTag}_{groupTag}_{csId}";
            emittedCsByKey[key] = csName;

            var body = new List<IniStmtNode>
            {
                new IniAssignmentStmt(0, IniStmtPhase.Normal, "scope", "caller", CleanTargetExpr: "caller"),
                new IniAssignmentStmt(0, IniStmtPhase.Normal, "ps_epilogue", manifestRel, CleanTargetExpr: manifestRel)
            };
            if (!string.IsNullOrWhiteSpace(auxCsv))
            {
                body.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "ps_aux_slots", auxCsv, CleanTargetExpr: auxCsv));
            }
            body.Add(new IniDrawStmt(0, IniStmtPhase.Normal, drawCmd, drawArgs, drawStmt.IsAuto, drawStmt.ParsedIndexedArgs));
            newlyEmittedCs.Add(new IniSectionNode(csName, IniSectionKind.CustomShader, 0, 0, body));
            return csName;
        }

        foreach (var st in stmts)
        {
            if (st is IniAssignmentStmt a)
            {
                var psM = PsTexSlotRegex.Match(a.LeftTarget.Trim());
                if (psM.Success && int.TryParse(psM.Groups["slot"].Value, out var sl) && activeSlotSet.Contains(sl))
                {
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (!rhs.Equals("null", StringComparison.OrdinalIgnoreCase))
                    {
                        highActive = true;
                    }
                }
                else if (IniParamTargetRegex.IsMatch(a.LeftTarget.Trim()))
                {
                    // IniParams assignments stay intact verbatim!
                }
                outStmts.Add(st);
                continue;
            }

            if (st is IniRunStmt r)
            {
                var target = r.TargetSection.Trim();
                if (setupCmds.Contains(target))
                {
                    highActive = true;
                }
                else if (clearCmds.Contains(target))
                {
                    highActive = false;
                }
                outStmts.Add(st);
                continue;
            }

            if (st is IniIfChainStmt ic)
            {
                var anyBrChanged = false;
                var newBranches = new List<IniIfBranch>(ic.Branches.Count);
                foreach (var br in ic.Branches)
                {
                    var newBody = RewriteConsumerDrawsForInline(
                        br.Body,
                        groupTag,
                        mainManifestRel,
                        mainAuxCsv,
                        outlineManifestRel,
                        outlineAuxCsv,
                        activeSlotSet,
                        setupCmds,
                        clearCmds,
                        highActive,
                        emittedCsByKey,
                        newlyEmittedCs,
                        out var brChanged);
                    anyBrChanged |= brChanged;
                    newBranches.Add(brChanged ? br with { Body = newBody } : br);
                }
                if (anyBrChanged)
                {
                    changed = true;
                    outStmts.Add(ic with { Branches = newBranches });
                }
                else
                {
                    outStmts.Add(ic);
                }
                continue;
            }

            if (st is IniDrawStmt drawStmt && highActive)
            {
                var mainCsName = GetOrCreateInlineCustomShader("Main", mainManifestRel, mainAuxCsv, drawStmt);
                var colorCond = $"{Dx12ModService.SharedIsColorPassVarName} == 1";
                var branches = new List<IniIfBranch>
                {
                    new(
                        drawStmt.LineNumber,
                        colorCond,
                        IniExprParser.TryParse(colorCond, out _),
                        [new IniRunStmt(drawStmt.LineNumber, IniStmtPhase.Normal, mainCsName)])
                };

                if (!string.IsNullOrWhiteSpace(outlineManifestRel))
                {
                    var outlineCsName = GetOrCreateInlineCustomShader("Outline", outlineManifestRel, outlineAuxCsv, drawStmt);
                    var outlineCond = $"{Dx12ModService.SharedIsOutlinePassVarName} == 1";
                    branches.Add(new IniIfBranch(
                        drawStmt.LineNumber,
                        outlineCond,
                        IniExprParser.TryParse(outlineCond, out _),
                        [new IniRunStmt(drawStmt.LineNumber, IniStmtPhase.Normal, outlineCsName)]));
                }

                branches.Add(new IniIfBranch(drawStmt.LineNumber, null, null, [drawStmt]));
                outStmts.Add(new IniIfChainStmt(drawStmt.LineNumber, branches));
                changed = true;
                continue;
            }

            outStmts.Add(st);
        }

        return outStmts;
    }

    private static List<int> GetDeclaredTex2DSlots(MatchedShaderRegexIntent intent)
    {
        var set = new SortedSet<int>();
        if (!string.IsNullOrWhiteSpace(intent.InsertDeclarationsText))
        {
            foreach (Match m in Regex.Matches(intent.InsertDeclarationsText, @"dcl_resource_texture2d\s*(?:\([^)]*\))?\s+t(?<slot>\d+)\b", RegexOptions.IgnoreCase))
            {
                if (int.TryParse(m.Groups["slot"].Value, out var sl) && sl is >= 1 and <= 119)
                {
                    set.Add(sl);
                }
            }
        }
        foreach (var sl in intent.DeclaredHighSrvSlots)
        {
            if (sl is >= 1 and <= 119) set.Add(sl);
        }
        return set.ToList();
    }

    private static (HashSet<string> SetupCmds, HashSet<string> ClearCmds) ClassifyHighSlotCommandLists(
        ModExecutionGraph meg,
        HashSet<int> highSlotSet)
    {
        var directSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directNullOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cmdHasDraw = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind != IniSectionKind.CommandList) continue;
                var writesNonNull = false;
                var writesNull = false;
                var hasDraw = false;
                foreach (var st in EnumerateAll(sec.Statements))
                {
                    if (st is IniDrawStmt) hasDraw = true;
                    if (st is IniAssignmentStmt a)
                    {
                        var m = PsTexSlotRegex.Match(a.LeftTarget.Trim());
                        if (m.Success && int.TryParse(m.Groups["slot"].Value, out var sl) && highSlotSet.Contains(sl))
                        {
                            var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                            if (rhs.Equals("null", StringComparison.OrdinalIgnoreCase)) writesNull = true;
                            else writesNonNull = true;
                        }
                    }
                }
                if (hasDraw) cmdHasDraw.Add(sec.Name);
                if (writesNonNull && !hasDraw) directSet.Add(sec.Name);
                else if (writesNull && !writesNonNull && !hasDraw) directNullOnly.Add(sec.Name);
            }
        }

        var setup = new HashSet<string>(directSet, StringComparer.OrdinalIgnoreCase);
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (caller, callees) in meg.CallGraph)
            {
                if (setup.Contains(caller) || cmdHasDraw.Contains(caller)) continue;
                var found = meg.FindSection(caller);
                if (found is null || found.Value.Section.Kind != IniSectionKind.CommandList) continue;
                if (callees.Any(setup.Contains))
                {
                    setup.Add(caller);
                    directNullOnly.Remove(caller);
                    changed = true;
                }
            }
        }

        return (setup, directNullOnly);
    }

    private static bool AnySectionWritesHighSlotDirectly(ModExecutionGraph meg, HashSet<int> highSlotSet)
    {
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind is not (IniSectionKind.TextureOverride or IniSectionKind.CommandList)) continue;
                foreach (var st in EnumerateAll(sec.Statements))
                {
                    if (st is IniAssignmentStmt a)
                    {
                        var m = PsTexSlotRegex.Match(a.LeftTarget.Trim());
                        if (m.Success && int.TryParse(m.Groups["slot"].Value, out var sl) && highSlotSet.Contains(sl))
                        {
                            var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                            if (!rhs.Equals("null", StringComparison.OrdinalIgnoreCase)) return true;
                        }
                    }
                }
            }
        }
        return false;
    }

    private static bool StatementsTouchHighSlots(
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<int> highSlotSet,
        HashSet<string> setupCmds,
        HashSet<string> clearCmds)
    {
        foreach (var st in EnumerateAll(stmts))
        {
            if (st is IniRunStmt r && (setupCmds.Contains(r.TargetSection.Trim()) || clearCmds.Contains(r.TargetSection.Trim())))
            {
                return true;
            }
            if (st is IniAssignmentStmt a)
            {
                var m = PsTexSlotRegex.Match(a.LeftTarget.Trim());
                if (m.Success && int.TryParse(m.Groups["slot"].Value, out var sl) && highSlotSet.Contains(sl))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static void RetainAllResourcesInHighSlotBindings(
        ModExecutionGraph meg,
        HashSet<int> activeSlotSet,
        HashSet<string> setupCmds)
    {
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind is not (IniSectionKind.TextureOverride or IniSectionKind.CommandList)) continue;
                var inSetup = setupCmds.Contains(sec.Name);
                foreach (var st in EnumerateAll(sec.Statements))
                {
                    if (st is not IniAssignmentStmt a) continue;
                    var psM = PsTexSlotRegex.Match(a.LeftTarget.Trim());
                    if (!inSetup && (!psM.Success || !int.TryParse(psM.Groups["slot"].Value, out var sl) || !activeSlotSet.Contains(sl)))
                    {
                        continue;
                    }
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (rhs.StartsWith("ref ", StringComparison.OrdinalIgnoreCase)) rhs = rhs[4..].Trim();
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && !rhs.Contains('\\'))
                    {
                        meg.RetainedExtraResourceNames.Add(rhs);
                    }
                }
            }
        }
    }

    private static IEnumerable<IniStmtNode> EnumerateAll(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var st in stmts)
        {
            yield return st;
            if (st is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    foreach (var sub in EnumerateAll(br.Body))
                    {
                        yield return sub;
                    }
                }
            }
        }
    }
}
