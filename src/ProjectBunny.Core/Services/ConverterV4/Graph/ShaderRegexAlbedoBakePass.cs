using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Contracts;
using ProjectBunny.Core.Services.ConverterV4.Reflection;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Graph Pass: Lifts DX11 <see cref="ShaderRegexIntentKind.AlbedoSurfaceBakeInjection"/> patches
/// into samplerless SM6 Compute Shaders (<see cref="DxbcAsmToHlslLifter"/>) and hoists on-demand
/// dirty-checked <c>RWTexture2D</c> offscreen Albedo baking into <c>[CommandList_PreSkin_*]</c>.
/// Zero runtime modifications required; completely agnostic to author, character, or slot numbers.
/// </summary>
internal static class ShaderRegexAlbedoBakePass
{
    private static readonly Regex PsTexSlotRegex = new(
        @"^ps-t(?<slot>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ZzmiDiffuseSlotRegex = new(
        @"^(?:Resource\\(?:ZZMI|PB|SlotFix)\\Diffuse|ps-t3)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ZzmiAnyPbrSlotRegex = new(
        @"^(?:Resource\\(?:ZZMI|PB|SlotFix)\\(?:Diffuse|NormalMap|LightMap|MaterialMap|GlowMap|FXMap)|ps-t[3-7])$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex IniParamTargetRegex = new(
        @"^[xyzw](?<slot>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GlobalVarRefRegex = new(
        @"(?<![\\A-Za-z0-9_.])(\$[A-Za-z_][A-Za-z0-9_]*)\b",
        RegexOptions.Compiled);

    private static readonly Regex ExternalIgnoredRunRegex = new(
        @"^CommandList\\(?:KatFXMatcap|KatMatcapFX|RabbitFX|ZZMI|SlotFix|PB)\\",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const string AlbedoOpticsDxilpRelPath = "shaders/pb_albedo_optics_v1.dxilp";

    private sealed class BakeConsumerSlot
    {
        public required int SlotIndex { get; init; }
        public required string OutputResourceName { get; init; }
        public string? GrazeResourceName { get; init; }
        public string? FaceResourceName { get; init; }
        public required string BakeShaderName { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required List<IniStmtNode> DiffuseSetupStmts { get; init; }
        public required List<IniStmtNode> HighSlotSetupStmts { get; init; }
        public required HashSet<string> GuardConditions { get; init; }
    }

    public static void Apply(ModExecutionGraph meg, int maxBakeDim = 8192)
    {
        if (!meg.HasActiveInis || meg.AnyDx12 || !DxcCompilerInterop.IsAvailable)
        {
            return;
        }

        var candidates = meg.ShaderRegexIntents
            .Where(i => i.Kind == ShaderRegexIntentKind.AlbedoSurfaceBakeInjection
                        && !meg.LiftedInlineRegexNames.Contains(i.BaseSectionName))
            .ToList();
        if (candidates.Count == 0)
        {
            return;
        }

        // Group register-allocation variants (e.g. Sheer_A/B/C/D) sharing the same high SRV slot set.
        var groups = candidates
            .GroupBy(i => string.Join(",", i.DeclaredHighSrvSlots.Where(s => s is >= 1 and <= 119).Distinct().OrderBy(s => s)))
            .Where(g => !string.IsNullOrEmpty(g.Key))
            .OrderByDescending(g => g.First().DeclaredHighSrvSlots.Count)
            .ToList();

        var declaredGlobals = CollectDeclaredGlobals(meg);
        var addedSections = new List<IniSectionNode>();
        var addedConstants = new List<IniStmtNode>();
        var groupIndex = 0;

        foreach (var grp in groups)
        {
            var members = grp.ToList();
            var canonical = members
                .OrderByDescending(m => string.Equals(m.AlbedoWriteSwizzle, "xyz", StringComparison.OrdinalIgnoreCase))
                .ThenBy(m => m.BaseSectionName, StringComparer.OrdinalIgnoreCase)
                .First();

            var lifted = DxbcAsmToHlslLifter.TryLiftToComputeHlsl(canonical);
            if (!lifted.Succeeded || string.IsNullOrWhiteSpace(lifted.ComputeHlslSource))
            {
                meg.Diagnostics.AddWarning(
                    "V4_ALBEDO_REGEX_LIFT_FAILED",
                    nameof(ShaderRegexAlbedoBakePass),
                    canonical.BaseSectionName,
                    $"[V4 ShaderRegex 提升回退] [{canonical.BaseSectionName}] 未能自动提升为 SM6 Compute 烘焙着色器（{lifted.FailureReason}），将安全回退至剥离降级。");
                continue;
            }

            var hlslBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(lifted.ComputeHlslSource);
            var sha8 = Convert.ToHexString(SHA256.HashData(hlslBytes))[..8].ToLowerInvariant();
            var csoRel = $@"shaders\pb_albedo_bake_{sha8}.cso";
            var compiled = DxcCompilerInterop.CompileToSm6(hlslBytes, $"pb_albedo_bake_{sha8}.hlsl", HlslStageKind.Compute);
            if (!compiled.Succeeded || compiled.DxilBytecode is not { Length: > 0 })
            {
                meg.Diagnostics.AddWarning(
                    "V4_ALBEDO_REGEX_COMPILE_FAILED",
                    nameof(ShaderRegexAlbedoBakePass),
                    canonical.BaseSectionName,
                    $"[V4 ShaderRegex 编译回退] [{canonical.BaseSectionName}] 提升后的 HLSL 未能通过 DXC SM6 编译（{compiled.Diagnostics}），将安全回退至剥离降级。");
                continue;
            }

            var highSlotSet = new HashSet<int>(
                canonical.DeclaredHighSrvSlots.Where(s => s is >= 1 and <= 119)
                    .Concat(lifted.BoundTextureSlots));
            var iniSlotSet = new HashSet<int>(lifted.ReferencedIniParamSlots);

            // Classify helper CommandLists as Setup (writes non-null ps-tK for K in highSlotSet) or Clear (writes only null ps-tK).
            var (setupCmds, clearCmds) = ClassifyHighSlotCommandLists(meg, highSlotSet);
            if (setupCmds.Count == 0 && !AnySectionWritesHighSlotDirectly(meg, highSlotSet))
            {
                continue;
            }

            var clonedSetupNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var clonedSetupSections = new List<IniSectionNode>();
            var bakeSlots = new List<BakeConsumerSlot>();
            var slotBySignature = new Dictionary<string, BakeConsumerSlot>(StringComparer.Ordinal);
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

                    if (!StatementsTouchHighSlots(sec.Statements, highSlotSet, setupCmds, clearCmds))
                    {
                        newSecs.Add(sec);
                        continue;
                    }

                    var initialDiff = new List<IniStmtNode>();
                    var rewritten = RewriteConsumerStatements(
                        sec.Statements,
                        meg,
                        groupIndex,
                        csoRel,
                        lifted.UsesViewNormalDot,
                        maxBakeDim,
                        highSlotSet,
                        iniSlotSet,
                        setupCmds,
                        clearCmds,
                        initialDiff,
                        clonedSetupNames,
                        clonedSetupSections,
                        bakeSlots,
                        slotBySignature,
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

            if (!modifiedAnyDraw || bakeSlots.Count == 0)
            {
                continue;
            }

            meg.UpdateDocuments(updatedDocs);
            meg.RegisterPrecompiledArtifact(csoRel, compiled.DxilBytecode, compiled.SignedDxil);
            var needsGrazeAlpha = lifted.UsesViewNormalDot && (lifted.CelSoften is not null || lifted.PaintBlend is not null);
            if (lifted.UsesViewNormalDot)
            {
                var ic = System.Globalization.CultureInfo.InvariantCulture;
                var basisLine = new StringBuilder();
                basisLine.Append($"albedo_ndv_basis = slot=3, n0={DxbcAsmToHlslLifter.BasisNodeGraze.ToString("0.###", ic)}, n1={DxbcAsmToHlslLifter.BasisNodeMid.ToString("0.###", ic)}, n2={DxbcAsmToHlslLifter.BasisNodeFace.ToString("0.###", ic)}, aux_graze=0, aux_face=1");
                if (lifted.CelSoften is { } cs)
                {
                    basisLine.Append($", cel_base={cs.BaseValue.ToString("0.######", ic)}, cel_ndl={cs.NdlScale.ToString("0.######", ic)}");
                }
                if (lifted.PaintBlend is { } pb)
                {
                    basisLine.Append($", paint_blend={pb.BlendWeight.ToString("0.######", ic)}, paint_base={pb.BaseScale.ToString("0.######", ic)}, paint_ndl={pb.NdlScale.ToString("0.######", ic)}");
                }
                var dxilpText =
                    "; PB_DXIL_EPILOGUE_V1\n" +
                    "uses_iniparams_buffer = 0\n" +
                    basisLine.ToString() + "\n";
                meg.RegisterPrecompiledArtifact(
                    AlbedoOpticsDxilpRelPath,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(dxilpText),
                    signed: false);
            }
            foreach (var m in members)
            {
                meg.LiftedAlbedoRegexNames.Add(m.BaseSectionName);
            }

            // Retain all texture resources referenced by cloned setup CommandLists and consumer Diffuse setups.
            foreach (var csSec in clonedSetupSections)
            {
                addedSections.Add(csSec);
                CollectAndRetainResources(csSec.Statements, meg);
            }

            var driverStmts = new List<IniStmtNode>
            {
                new IniVarDeclStmt(0, IsGlobal: false, IsPersist: false, IsLocal: true, VariableName: "$pb_albk_dirty", InitialValueExpr: "0")
            };
            var bakeShaderSections = new List<IniSectionNode>();

            foreach (var slot in bakeSlots)
            {
                CollectAndRetainResources(slot.DiffuseSetupStmts, meg);
                CollectAndRetainResources(slot.HighSlotSetupStmts, meg);

                // Register persistent RWTexture2D output resource (mid node -> ps-t3 fallback).
                var resSec = new IniSectionNode(
                    slot.OutputResourceName,
                    IniSectionKind.Resource,
                    0,
                    0,
                    [
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "type", "RWTexture2D"),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "format", "R16G16B16A16_FLOAT"),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "width", slot.Width.ToString()),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "height", slot.Height.ToString()),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "mips", "1"),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "array", "1"),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "msaa", "1"),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "mode", "uav")
                    ]);
                addedSections.Add(resSec);
                meg.RetainedExtraResourceNames.Add(slot.OutputResourceName);

                if (!string.IsNullOrEmpty(slot.GrazeResourceName) && !string.IsNullOrEmpty(slot.FaceResourceName))
                {
                    var auxWidth = slot.Width >= 1024 ? Math.Max(1, slot.Width / 2) : slot.Width;
                    var auxHeight = slot.Height >= 1024 ? Math.Max(1, slot.Height / 2) : slot.Height;
                    var auxSpecs = new (string Name, string Format)[]
                    {
                        (slot.GrazeResourceName!, needsGrazeAlpha ? "R16G16B16A16_FLOAT" : "R11G11B10_FLOAT"),
                        (slot.FaceResourceName!, "R11G11B10_FLOAT")
                    };
                    foreach (var (auxResName, auxFmt) in auxSpecs)
                    {
                        addedSections.Add(new IniSectionNode(
                            auxResName,
                            IniSectionKind.Resource,
                            0,
                            0,
                            [
                                new IniAssignmentStmt(0, IniStmtPhase.Normal, "type", "RWTexture2D"),
                                new IniAssignmentStmt(0, IniStmtPhase.Normal, "format", auxFmt),
                                new IniAssignmentStmt(0, IniStmtPhase.Normal, "width", auxWidth.ToString()),
                                new IniAssignmentStmt(0, IniStmtPhase.Normal, "height", auxHeight.ToString()),
                                new IniAssignmentStmt(0, IniStmtPhase.Normal, "mips", "1"),
                                new IniAssignmentStmt(0, IniStmtPhase.Normal, "array", "1"),
                                new IniAssignmentStmt(0, IniStmtPhase.Normal, "msaa", "1"),
                                new IniAssignmentStmt(0, IniStmtPhase.Normal, "mode", "uav")
                            ]));
                        meg.RetainedExtraResourceNames.Add(auxResName);
                    }
                    meg.AlbedoOpticsByBakeResource[slot.OutputResourceName] = new V4AlbedoOpticsBinding(
                        AlbedoOpticsDxilpRelPath,
                        slot.GrazeResourceName!,
                        slot.FaceResourceName!);
                }

                var dispX = (slot.Width + 7) / 8;
                var dispY = (slot.Height + 7) / 8;
                var shaderSec = new IniSectionNode(
                    slot.BakeShaderName,
                    IniSectionKind.CustomShader,
                    0,
                    0,
                    [
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs", csoRel),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "cache_on_iniparams", "auto"),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "dispatch", $"{dispX}, {dispY}, 1")
                    ]);
                bakeShaderSections.Add(shaderSec);

                // Collect all global variables read across this slot's Diffuse setup + HighSlot setup + transitive cloned CommandLists.
                var depGlobals = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                var clonedByName = clonedSetupSections.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
                var visitedCmds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectReadGlobals(slot.DiffuseSetupStmts, declaredGlobals, meg, clonedByName, visitedCmds, depGlobals);
                CollectReadGlobals(slot.HighSlotSetupStmts, declaredGlobals, meg, clonedByName, visitedCmds, depGlobals);

                var initVar = $"$pb_albk_init_{groupIndex}_{slot.SlotIndex}";
                addedConstants.Add(new IniVarDeclStmt(0, IsGlobal: true, IsPersist: false, IsLocal: false, VariableName: initVar, InitialValueExpr: "0"));

                var prevVarPairs = new List<(string SrcVar, string PrevVar)>();
                var vIdx = 0;
                foreach (var gv in depGlobals)
                {
                    var pv = $"$pb_albk_p_{groupIndex}_{slot.SlotIndex}_{vIdx++}";
                    addedConstants.Add(new IniVarDeclStmt(0, IsGlobal: true, IsPersist: false, IsLocal: false, VariableName: pv, InitialValueExpr: "-999999"));
                    prevVarPairs.Add((gv, pv));
                }

                // Build dirty-check driver block for this slot.
                driverStmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "$pb_albk_dirty", "0"));
                driverStmts.Add(new IniIfChainStmt(0, [
                    new IniIfBranch(0, $"{initVar} == 0", null, [
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "$pb_albk_dirty", "1")
                    ])
                ]));
                foreach (var (srcVar, prevVar) in prevVarPairs)
                {
                    driverStmts.Add(new IniIfChainStmt(0, [
                        new IniIfBranch(0, $"{srcVar} != {prevVar}", null, [
                            new IniAssignmentStmt(0, IniStmtPhase.Normal, "$pb_albk_dirty", "1")
                        ])
                    ]));
                }

                var runBody = new List<IniStmtNode>
                {
                    new IniAssignmentStmt(0, IniStmtPhase.Normal, initVar, "1")
                };
                foreach (var (srcVar, prevVar) in prevVarPairs)
                {
                    runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, prevVar, srcVar));
                }

                // Clear high slots & IniParams before running this slot's setup so stale state never leaks across slots.
                foreach (var hs in highSlotSet.OrderBy(x => x))
                {
                    runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, $"cs-t{hs}", "null"));
                }
                foreach (var ip in iniSlotSet.OrderBy(x => x))
                {
                    runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, $"x{ip}", "0"));
                    runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, $"y{ip}", "0"));
                    runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, $"z{ip}", "0"));
                    runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, $"w{ip}", "0"));
                }

                runBody.AddRange(slot.DiffuseSetupStmts);
                runBody.AddRange(slot.HighSlotSetupStmts);
                runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-u0", slot.OutputResourceName));
                if (!string.IsNullOrEmpty(slot.GrazeResourceName) && !string.IsNullOrEmpty(slot.FaceResourceName))
                {
                    runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-u1", slot.GrazeResourceName!));
                    runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-u2", slot.FaceResourceName!));
                }
                runBody.Add(new IniRunStmt(0, IniStmtPhase.Normal, slot.BakeShaderName));

                // Clean up compute bindings and IniParams after dispatch.
                runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-t0", "null"));
                runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-u0", "null"));
                if (!string.IsNullOrEmpty(slot.GrazeResourceName) && !string.IsNullOrEmpty(slot.FaceResourceName))
                {
                    runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-u1", "null"));
                    runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-u2", "null"));
                }
                foreach (var hs in highSlotSet.OrderBy(x => x))
                {
                    runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, $"cs-t{hs}", "null"));
                }
                foreach (var ip in iniSlotSet.OrderBy(x => x))
                {
                    runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, $"x{ip}", "0"));
                    runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, $"y{ip}", "0"));
                    runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, $"z{ip}", "0"));
                    runBody.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, $"w{ip}", "0"));
                }

                driverStmts.Add(new IniIfChainStmt(0, [
                    new IniIfBranch(0, "$pb_albk_dirty == 1", null, runBody)
                ]));
            }

            var driverCmdName = $"CommandList_PbAlbedoBake_Driver_{groupIndex}";
            meg.HoistedComputeTextureBakes.Add(new V4HoistedComputeTextureBakePlan(
                SourceCommandListName: string.Empty,
                HoistedCommandListName: driverCmdName,
                CapturedSourceAliasResource: null,
                HoistedCommandListStatements: driverStmts,
                EmittedBakeShaderSections: bakeShaderSections,
                AttachToAllSkinPrimaryParts: true));

            meg.Diagnostics.AddInfo(
                "V4_ALBEDO_REGEX_LIFTED_BAKE",
                nameof(ShaderRegexAlbedoBakePass),
                canonical.BaseSectionName,
                $"已将 DX11 ShaderRegex 材质注入 [{string.Join(", ", members.Select(m => m.BaseSectionName))}] 自动提升并编译为签名 SM6 Compute 离屏按需烘焙管线（{csoRel}，{lifted.LiftedInstructionCount} 条指令，{bakeSlots.Count} 个烘焙槽位）。");

            groupIndex++;
        }

        if (addedSections.Count > 0 || addedConstants.Count > 0)
        {
            AppendGeneratedSectionsAndConstants(meg, addedSections, addedConstants);
        }
    }

    private static List<IniStmtNode> RewriteConsumerStatements(
        IReadOnlyList<IniStmtNode> stmts,
        ModExecutionGraph meg,
        int groupIndex,
        string csoRel,
        bool usesViewNormalDot,
        int maxBakeDim,
        HashSet<int> highSlotSet,
        HashSet<int> iniSlotSet,
        HashSet<string> setupCmds,
        HashSet<string> clearCmds,
        List<IniStmtNode> inheritedDiffuseStmts,
        Dictionary<string, string> clonedSetupNames,
        List<IniSectionNode> clonedSetupSections,
        List<BakeConsumerSlot> bakeSlots,
        Dictionary<string, BakeConsumerSlot> slotBySignature,
        out bool changed)
    {
        changed = false;
        var outStmts = new List<IniStmtNode>(stmts.Count);
        var currentDiffuse = new List<IniStmtNode>(inheritedDiffuseStmts);
        var pendingHighSetup = new List<IniStmtNode>();
        var pendingInsertIdx = -1;

        for (var i = 0; i < stmts.Count; i++)
        {
            var st = stmts[i];

            if (st is IniIfChainStmt ic)
            {
                // Case 1: Pure Diffuse selector `if/else` (assigns Diffuse in branches, no drawindexed, no high slots).
                if (IsPureDiffuseSelectorBlock(ic))
                {
                    currentDiffuse = [RewriteDiffuseStmtsToCsT0(ic)];
                    outStmts.Add(ic);
                    continue;
                }

                // Case 2: Pure HighSlot/IniParam setup block (e.g. `if $pubic_style > 0 { x178 = ...; ps-t84 = ref ... }`)
                // immediately preceding a drawindexed.
                if (IsPureHighSlotOrIniBlock(ic, highSlotSet, iniSlotSet, setupCmds)
                    && HasUpcomingDrawIndexed(stmts, i + 1))
                {
                    if (pendingInsertIdx < 0) pendingInsertIdx = outStmts.Count;
                    pendingHighSetup.Add(CloneAndRewriteHighSlotStmt(ic, meg, highSlotSet, setupCmds, clonedSetupNames, clonedSetupSections));
                    changed = true;
                    continue;
                }

                // Case 3: General control-flow block containing draws — recurse with inherited Diffuse state.
                var newBranches = new List<IniIfBranch>(ic.Branches.Count);
                var anyBrChanged = false;
                foreach (var br in ic.Branches)
                {
                    var newBody = RewriteConsumerStatements(
                        br.Body,
                        meg,
                        groupIndex,
                        csoRel,
                        usesViewNormalDot,
                        maxBakeDim,
                        highSlotSet,
                        iniSlotSet,
                        setupCmds,
                        clearCmds,
                        currentDiffuse,
                        clonedSetupNames,
                        clonedSetupSections,
                        bakeSlots,
                        slotBySignature,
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

            if (st is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();

                if (ZzmiDiffuseSlotRegex.IsMatch(lhs))
                {
                    currentDiffuse = [a with { LeftTarget = "cs-t0" }];
                    outStmts.Add(a);
                    continue;
                }

                var psM = PsTexSlotRegex.Match(lhs);
                if (psM.Success && int.TryParse(psM.Groups["slot"].Value, out var psSlot) && highSlotSet.Contains(psSlot))
                {
                    if (!rhs.Equals("null", StringComparison.OrdinalIgnoreCase))
                    {
                        if (pendingInsertIdx < 0) pendingInsertIdx = outStmts.Count;
                        pendingHighSetup.Add(a with { LeftTarget = $"cs-t{psSlot}" });
                    }
                    // Strip both set and post-draw `ps-tK = null` from 3D Draw.
                    changed = true;
                    continue;
                }

                var ipM = IniParamTargetRegex.Match(lhs);
                if (ipM.Success && int.TryParse(ipM.Groups["slot"].Value, out var ipSlot) && iniSlotSet.Contains(ipSlot))
                {
                    if (pendingHighSetup.Count > 0 && HasUpcomingDrawIndexed(stmts, i + 1))
                    {
                        pendingHighSetup.Add(a);
                    }
                    // Strip direct IniParam reset/setup tied to lifted ShaderRegex from 3D Draw.
                    changed = true;
                    continue;
                }

                outStmts.Add(a);
                continue;
            }

            if (st is IniRunStmt r)
            {
                var target = r.TargetSection.Trim();
                if (setupCmds.Contains(target))
                {
                    if (pendingInsertIdx < 0) pendingInsertIdx = outStmts.Count;
                    var clonedName = GetOrCreateClonedSetupCommandList(target, meg, highSlotSet, setupCmds, clonedSetupNames, clonedSetupSections);
                    pendingHighSetup.Add(r with { TargetSection = clonedName });
                    changed = true;
                    continue;
                }
                if (clearCmds.Contains(target))
                {
                    // Strip ShaderRegex Clear CommandList call from 3D Draw.
                    changed = true;
                    continue;
                }

                outStmts.Add(r);
                continue;
            }

            if (st is IniDrawStmt && pendingHighSetup.Count > 0 && currentDiffuse.Count > 0)
            {
                // Flush pending high-slot setup into a deduplicated BakeConsumerSlot.
                var sig = BuildConsumerSignature(currentDiffuse, pendingHighSetup);
                if (!slotBySignature.TryGetValue(sig, out var slot))
                {
                    var slotIdx = bakeSlots.Count;
                    var (w, h) = ResolveSourceDiffuseDimensions(currentDiffuse, meg, maxBakeDim);
                    slot = new BakeConsumerSlot
                    {
                        SlotIndex = slotIdx,
                        OutputResourceName = $"Resource_PbAlbedoBake_{groupIndex}_{slotIdx}",
                        GrazeResourceName = usesViewNormalDot ? $"Resource_PbAlbedoGraze_{groupIndex}_{slotIdx}" : null,
                        FaceResourceName = usesViewNormalDot ? $"Resource_PbAlbedoFace_{groupIndex}_{slotIdx}" : null,
                        BakeShaderName = $"CustomShader_PbAlbedoBake_{groupIndex}_{slotIdx}",
                        Width = w,
                        Height = h,
                        DiffuseSetupStmts = currentDiffuse.ToList(),
                        HighSlotSetupStmts = pendingHighSetup.ToList(),
                        GuardConditions = new HashSet<string>(StringComparer.Ordinal)
                    };
                    bakeSlots.Add(slot);
                    slotBySignature[sig] = slot;
                }

                // Insert baked Diffuse binding + SetTextures at the original setup site (BEFORE any subsequent
                // RabbitFX / GlowMap CommandList runs so SetTextures never clobbers ps-t7 GlowMap).
                var insertAt = pendingInsertIdx >= 0 && pendingInsertIdx <= outStmts.Count ? pendingInsertIdx : outStmts.Count;
                outStmts.Insert(insertAt, new IniAssignmentStmt(st.LineNumber, IniStmtPhase.Normal, @"Resource\ZZMI\Diffuse", $"ref {slot.OutputResourceName}", IniBindModifier.Ref, CleanTargetExpr: slot.OutputResourceName));
                outStmts.Insert(insertAt + 1, new IniRunStmt(st.LineNumber, IniStmtPhase.Normal, @"CommandList\ZZMI\SetTextures"));
                outStmts.Add(st);
                pendingHighSetup.Clear();
                pendingInsertIdx = -1;
                changed = true;
                continue;
            }

            outStmts.Add(st);
        }

        return outStmts;
    }

    private static string GetOrCreateClonedSetupCommandList(
        string origName,
        ModExecutionGraph meg,
        HashSet<int> highSlotSet,
        HashSet<string> setupCmds,
        Dictionary<string, string> clonedSetupNames,
        List<IniSectionNode> clonedSetupSections)
    {
        if (clonedSetupNames.TryGetValue(origName, out var existing))
        {
            return existing;
        }

        var safeOrig = Regex.Replace(origName, @"[^A-Za-z0-9_]", "_");
        if (safeOrig.StartsWith("CommandList_", StringComparison.OrdinalIgnoreCase))
        {
            safeOrig = safeOrig["CommandList_".Length..];
        }
        else if (safeOrig.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase))
        {
            safeOrig = safeOrig["CommandList".Length..];
        }
        var clonedName = $"CommandList_PbAlbSetup_{safeOrig}";
        clonedSetupNames[origName] = clonedName;

        var found = meg.FindSection(origName);
        if (found is null)
        {
            return origName;
        }

        var rewritten = RewriteSetupBody(found.Value.Section.Statements, meg, highSlotSet, setupCmds, clonedSetupNames, clonedSetupSections);
        clonedSetupSections.Add(new IniSectionNode(clonedName, IniSectionKind.CommandList, 0, 0, rewritten));
        return clonedName;
    }

    private static List<IniStmtNode> RewriteSetupBody(
        IReadOnlyList<IniStmtNode> stmts,
        ModExecutionGraph meg,
        HashSet<int> highSlotSet,
        HashSet<string> setupCmds,
        Dictionary<string, string> clonedSetupNames,
        List<IniSectionNode> clonedSetupSections)
    {
        var result = new List<IniStmtNode>(stmts.Count);
        foreach (var st in stmts)
        {
            if (st is IniIfChainStmt ic)
            {
                var branches = ic.Branches
                    .Select(br => br with { Body = RewriteSetupBody(br.Body, meg, highSlotSet, setupCmds, clonedSetupNames, clonedSetupSections) })
                    .ToList();
                result.Add(ic with { Branches = branches });
            }
            else if (st is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                var psM = PsTexSlotRegex.Match(lhs);
                if (psM.Success && int.TryParse(psM.Groups["slot"].Value, out var slot))
                {
                    if (highSlotSet.Contains(slot))
                    {
                        result.Add(a with { LeftTarget = $"cs-t{slot}" });
                    }
                    // Drop unrelated ps-t assignments (e.g. `ps-t125 = null` clearing external plugins).
                    continue;
                }
                result.Add(a);
            }
            else if (st is IniRunStmt r)
            {
                var target = r.TargetSection.Trim();
                if (ExternalIgnoredRunRegex.IsMatch(target))
                {
                    continue;
                }
                var subCloned = GetOrCreateClonedSetupCommandList(target, meg, highSlotSet, setupCmds, clonedSetupNames, clonedSetupSections);
                result.Add(r with { TargetSection = subCloned });
            }
            else if (st is not IniDrawStmt)
            {
                result.Add(st);
            }
        }
        return result;
    }

    private static IniStmtNode CloneAndRewriteHighSlotStmt(
        IniStmtNode st,
        ModExecutionGraph meg,
        HashSet<int> highSlotSet,
        HashSet<string> setupCmds,
        Dictionary<string, string> clonedSetupNames,
        List<IniSectionNode> clonedSetupSections) =>
        RewriteSetupBody([st], meg, highSlotSet, setupCmds, clonedSetupNames, clonedSetupSections).First();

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

        // Propagate Setup transitively to callers that do NOT themselves execute draws (e.g. CommandListApplyStockings -> BindStockingBand).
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

    private static bool IsPureDiffuseSelectorBlock(IniIfChainStmt ic)
    {
        var sawDiffuse = false;
        foreach (var st in EnumerateAll([ic]))
        {
            if (st is IniIfChainStmt) continue;
            if (st is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                if (ZzmiDiffuseSlotRegex.IsMatch(lhs))
                {
                    sawDiffuse = true;
                    continue;
                }
                if (ZzmiAnyPbrSlotRegex.IsMatch(lhs))
                {
                    continue;
                }
            }
            return false;
        }
        return sawDiffuse;
    }

    private static IniStmtNode RewriteDiffuseStmtsToCsT0(IniStmtNode st)
    {
        if (st is IniIfChainStmt ic)
        {
            return ic with
            {
                Branches = ic.Branches
                    .Select(b => b with
                    {
                        Body = b.Body
                            .Where(child => child is IniIfChainStmt || (child is IniAssignmentStmt a && ZzmiDiffuseSlotRegex.IsMatch(a.LeftTarget.Trim())))
                            .Select(RewriteDiffuseStmtsToCsT0)
                            .ToList()
                    })
                    .ToList()
            };
        }
        if (st is IniAssignmentStmt a && ZzmiDiffuseSlotRegex.IsMatch(a.LeftTarget.Trim()))
        {
            return a with { LeftTarget = "cs-t0" };
        }
        return st;
    }

    private static bool IsPureHighSlotOrIniBlock(
        IniIfChainStmt ic,
        HashSet<int> highSlotSet,
        HashSet<int> iniSlotSet,
        HashSet<string> setupCmds)
    {
        var sawRelevant = false;
        foreach (var st in EnumerateAll([ic]))
        {
            if (st is IniIfChainStmt) continue;
            if (st is IniRunStmt r && setupCmds.Contains(r.TargetSection.Trim()))
            {
                sawRelevant = true;
                continue;
            }
            if (st is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                var psM = PsTexSlotRegex.Match(lhs);
                if (psM.Success && int.TryParse(psM.Groups["slot"].Value, out var psSl) && highSlotSet.Contains(psSl))
                {
                    sawRelevant = true;
                    continue;
                }
                var ipM = IniParamTargetRegex.Match(lhs);
                if (ipM.Success && int.TryParse(ipM.Groups["slot"].Value, out var ipSl) && iniSlotSet.Contains(ipSl))
                {
                    sawRelevant = true;
                    continue;
                }
            }
            return false;
        }
        return sawRelevant;
    }

    private static bool HasUpcomingDrawIndexed(IReadOnlyList<IniStmtNode> stmts, int startIdx)
    {
        for (var i = startIdx; i < stmts.Count; i++)
        {
            if (stmts[i] is IniDrawStmt) return true;
            if (stmts[i] is IniIfChainStmt ic && EnumerateAll([ic]).Any(s => s is IniDrawStmt)) return true;
        }
        return false;
    }

    private static string BuildConsumerSignature(List<IniStmtNode> diffStmts, List<IniStmtNode> highStmts)
    {
        var dummy = new IniSectionNode("Sig", IniSectionKind.CommandList, 0, 0, diffStmts.Concat(highStmts).ToList());
        return IniParser.FormatSection(dummy);
    }

    private static (int Width, int Height) ResolveSourceDiffuseDimensions(List<IniStmtNode> diffStmts, ModExecutionGraph meg, int maxBakeDim = 8192)
    {
        foreach (var st in EnumerateAll(diffStmts))
        {
            if (st is not IniAssignmentStmt a) continue;
            var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
            if (rhs.StartsWith("ref ", StringComparison.OrdinalIgnoreCase)) rhs = rhs[4..].Trim();
            if (meg.Resources.TryGetValue(rhs, out var rNode)
                && !string.IsNullOrWhiteSpace(rNode.ResolvedVfsPath)
                && meg.Vfs.HasBytes(rNode.ResolvedVfsPath))
            {
                var bytes = meg.Vfs.ReadBytes(rNode.ResolvedVfsPath);
                if (bytes.Length >= 20 && bytes[0] == (byte)'D' && bytes[1] == (byte)'D' && bytes[2] == (byte)'S' && bytes[3] == (byte)' ')
                {
                    var h = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12, 4));
                    var w = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16, 4));
                    if (w is >= 64 and <= 8192 && h is >= 64 and <= 8192)
                    {
                        var maxD = Math.Max(w, h);
                        if (maxBakeDim is >= 256 and < 8192 && maxD > maxBakeDim)
                        {
                            var scale = (double)maxBakeDim / maxD;
                            w = Math.Max(64, ((int)Math.Round(w * scale) / 8) * 8);
                            h = Math.Max(64, ((int)Math.Round(h * scale) / 8) * 8);
                        }
                        return (w, h);
                    }
                }
            }
        }
        return (2048, 2048);
    }

    private static HashSet<string> CollectDeclaredGlobals(ModExecutionGraph meg)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind != IniSectionKind.Constants) continue;
                foreach (var st in EnumerateAll(sec.Statements))
                {
                    if (st is IniVarDeclStmt vd && vd.IsGlobal && !string.IsNullOrWhiteSpace(vd.VariableName))
                    {
                        set.Add(vd.VariableName);
                    }
                    else if (st is IniAssignmentStmt a)
                    {
                        var m = GlobalVarRefRegex.Match(a.LeftTarget);
                        if (m.Success) set.Add(m.Groups[1].Value);
                    }
                }
            }
        }
        return set;
    }

    private static void CollectReadGlobals(
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> declaredGlobals,
        ModExecutionGraph meg,
        Dictionary<string, IniSectionNode> clonedByName,
        HashSet<string> visitedCmds,
        SortedSet<string> outGlobals)
    {
        var localsInScope = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var st in stmts)
        {
            if (st is IniVarDeclStmt vd)
            {
                if (vd.IsLocal && !string.IsNullOrWhiteSpace(vd.VariableName))
                {
                    localsInScope.Add(vd.VariableName);
                }
                if (!string.IsNullOrWhiteSpace(vd.InitialValueExpr))
                {
                    foreach (Match m in GlobalVarRefRegex.Matches(vd.InitialValueExpr))
                    {
                        var v = m.Groups[1].Value;
                        if (!localsInScope.Contains(v) && declaredGlobals.Contains(v)) outGlobals.Add(v);
                    }
                }
            }
            else if (st is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    if (!string.IsNullOrWhiteSpace(br.ConditionRaw))
                    {
                        foreach (Match m in GlobalVarRefRegex.Matches(br.ConditionRaw))
                        {
                            var v = m.Groups[1].Value;
                            if (!localsInScope.Contains(v) && declaredGlobals.Contains(v)) outGlobals.Add(v);
                        }
                    }
                    CollectReadGlobals(br.Body, declaredGlobals, meg, clonedByName, visitedCmds, outGlobals);
                }
            }
            else if (st is IniAssignmentStmt a)
            {
                foreach (Match m in GlobalVarRefRegex.Matches(a.RightRawValue))
                {
                    var v = m.Groups[1].Value;
                    if (!localsInScope.Contains(v) && declaredGlobals.Contains(v)) outGlobals.Add(v);
                }
            }
            else if (st is IniRunStmt r)
            {
                var target = r.TargetSection.Trim();
                if (!visitedCmds.Add(target)) continue;
                if (clonedByName.TryGetValue(target, out var clonedSec))
                {
                    CollectReadGlobals(clonedSec.Statements, declaredGlobals, meg, clonedByName, visitedCmds, outGlobals);
                }
                else if (meg.FindSection(target) is { } found)
                {
                    CollectReadGlobals(found.Section.Statements, declaredGlobals, meg, clonedByName, visitedCmds, outGlobals);
                }
            }
        }
    }

    private static void CollectAndRetainResources(IReadOnlyList<IniStmtNode> stmts, ModExecutionGraph meg)
    {
        foreach (var st in EnumerateAll(stmts))
        {
            if (st is not IniAssignmentStmt a) continue;
            var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
            if (rhs.StartsWith("ref ", StringComparison.OrdinalIgnoreCase)) rhs = rhs[4..].Trim();
            if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && !rhs.Contains('\\'))
            {
                meg.RetainedExtraResourceNames.Add(rhs);
            }
        }
    }

    private static void AppendGeneratedSectionsAndConstants(
        ModExecutionGraph meg,
        List<IniSectionNode> addedSections,
        List<IniStmtNode> addedConstants)
    {
        if (meg.Documents.Count == 0) return;

        var docs = meg.Documents.ToList();
        var constAppended = false;

        if (addedConstants.Count > 0)
        {
            for (var di = 0; di < docs.Count && !constAppended; di++)
            {
                var secs = docs[di].Sections.ToList();
                for (var si = 0; si < secs.Count; si++)
                {
                    if (secs[si].Kind == IniSectionKind.Constants)
                    {
                        var stmts = secs[si].Statements.ToList();
                        stmts.AddRange(addedConstants);
                        secs[si] = secs[si] with { Statements = stmts };
                        docs[di] = docs[di] with { Sections = secs };
                        constAppended = true;
                        break;
                    }
                }
            }
        }

        var firstSecs = docs[0].Sections.ToList();
        if (addedConstants.Count > 0 && !constAppended)
        {
            firstSecs.Insert(0, new IniSectionNode("Constants", IniSectionKind.Constants, 0, 0, addedConstants));
        }
        firstSecs.AddRange(addedSections);
        docs[0] = docs[0] with { Sections = firstSecs };
        meg.UpdateDocuments(docs);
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
