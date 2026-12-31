using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Graph;

namespace ProjectBunny.Core.Services.ConverterV4.Emit;

internal enum TextureSemanticRole
{
    Unknown = 0,
    Diffuse = 1,
    FaceDiffuse = 2,
    GlowMap = 3,
    NormalMap = 4,
    LightMap = 5,
    MaterialMap = 6,
    FxMask = 7
}

internal sealed record TextureOptimizationPolicy(
    string ResourceName,
    TextureSemanticRole Role,
    bool IsUiOrPresent,
    bool DimensionLocked,
    bool IsAlbedoBakeSource,
    int TargetMaxDim,
    bool? PreferredPngIsSrgb,
    long UncompressedDdsThresholdBytes,
    int UncompressedMinDim,
    long PngThresholdBytes,
    int PngMinDim);

/// <summary>
/// Analyzes a compiled V4 plan to derive safe, zero-hardcoding per-texture compression policies:
/// - Hard-exempts 2D UI / [Present] / font / menu resources.
/// - Dimension-locks textures bound to arbitrary Compute Shaders (cs-t*) or copy/copy_desc bake sources.
/// - Infers semantic PBR roles (FaceDiffuse / Diffuse / GlowMap vs NormalMap / LightMap / MaterialMap / FxMask)
///   for asymmetric Compact caps (Face 4K, Body/Material 2K) and strict PNG sRGB vs Linear color-space isolation.
/// </summary>
internal static class TextureSemanticAnalyzer
{
    private static readonly Regex ResourceTokenRegex = new(
        @"\b(Resource[A-Za-z0-9_.\-\\]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CopySourceRegex = new(
        @"^(?:copy_desc|copy)\s+(?<src>\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CsSrvSlotRegex = new(
        @"^cs-t\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static int ResolveAlbedoBakeMaxDim(TextureCompressionMode mode) => mode switch
    {
        TextureCompressionMode.Compact => 2048,
        TextureCompressionMode.Balanced => 4096,
        _ => 8192
    };

    public static Dictionary<string, TextureOptimizationPolicy> Analyze(
        V4CompiledPlan plan,
        TextureCompressionMode mode)
    {
        var policies = new Dictionary<string, TextureOptimizationPolicy>(StringComparer.OrdinalIgnoreCase);
        if (mode == TextureCompressionMode.Off)
        {
            return policies;
        }

        var meg = plan.Graph;
        var uiResources = CollectUiAndPresentResources(plan);
        var (dimensionLocked, albedoBakeSources) = CollectComputeAndCopyConstraints(plan);
        var roles = CollectSemanticRoles(plan);

        foreach (var resName in plan.LiveResourceNames)
        {
            if (resName.StartsWith(@"Resource\", StringComparison.OrdinalIgnoreCase)
                || !meg.Resources.TryGetValue(resName, out var rNode)
                || string.IsNullOrWhiteSpace(rNode.ResolvedVfsPath))
            {
                continue;
            }

            var isBuffer = (rNode.Properties.TryGetValue("type", out var tVal)
                            && tVal.Contains("Buffer", StringComparison.OrdinalIgnoreCase))
                           || rNode.ResolvedVfsPath.EndsWith(".buf", StringComparison.OrdinalIgnoreCase)
                           || rNode.ResolvedVfsPath.EndsWith(".ib", StringComparison.OrdinalIgnoreCase);
            if (isBuffer)
            {
                continue;
            }

            var isUi = uiResources.Contains(resName);
            var isDimLocked = dimensionLocked.Contains(resName);
            var isAlbedoSrc = albedoBakeSources.Contains(resName);
            var role = roles.TryGetValue(resName, out var r)
                ? r
                : InferFallbackRoleFromName(resName, rNode.ResolvedVfsPath);

            // Asymmetric Compact policy (Option A): keep FaceDiffuse sharp at 4K; cap other 3D channels at 2K.
            var targetMaxDim = mode switch
            {
                TextureCompressionMode.Balanced => 4096,
                TextureCompressionMode.Compact => role == TextureSemanticRole.FaceDiffuse ? 4096 : 2048,
                _ => int.MaxValue
            };

            bool? pngIsSrgb = role switch
            {
                TextureSemanticRole.Diffuse or TextureSemanticRole.FaceDiffuse or TextureSemanticRole.GlowMap => true,
                TextureSemanticRole.NormalMap or TextureSemanticRole.LightMap or TextureSemanticRole.MaterialMap or TextureSemanticRole.FxMask => false,
                _ => null // Unknown role: refuse to guess sRGB vs Linear for PNGs.
            };

            var (uncompBytes, uncompMinDim, pngBytes, pngMinDim) = mode switch
            {
                TextureCompressionMode.Compact => (2L * 1024 * 1024, 512, 1L * 1024 * 1024, 512),
                _ => (8L * 1024 * 1024, 1024, 2L * 1024 * 1024, 1024)
            };

            policies[resName] = new TextureOptimizationPolicy(
                ResourceName: resName,
                Role: role,
                IsUiOrPresent: isUi,
                DimensionLocked: isDimLocked,
                IsAlbedoBakeSource: isAlbedoSrc,
                TargetMaxDim: targetMaxDim,
                PreferredPngIsSrgb: pngIsSrgb,
                UncompressedDdsThresholdBytes: uncompBytes,
                UncompressedMinDim: uncompMinDim,
                PngThresholdBytes: pngBytes,
                PngMinDim: pngMinDim);
        }

        return policies;
    }

    private static HashSet<string> CollectUiAndPresentResources(V4CompiledPlan plan)
    {
        var uiRes = new HashSet<string>(plan.UiSavedSlotResources, StringComparer.OrdinalIgnoreCase);
        var sectionByName = new Dictionary<string, IniSectionNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var sec in plan.ReachableHelperSections)
        {
            sectionByName.TryAdd(sec.Name, sec);
        }
        foreach (var sec in plan.UiOverlayShaderSections)
        {
            sectionByName.TryAdd(sec.Name, sec);
        }
        foreach (var doc in plan.Graph.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                sectionByName.TryAdd(sec.Name, sec);
            }
        }

        // BFS from [Present] and UI overlay shaders, skipping compute bake sections.
        var computeSectionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cs in plan.TextureComputeShaders) computeSectionNames.Add(cs.Name);
        foreach (var cb in plan.ComputeBakePlans)
        {
            computeSectionNames.Add(cb.Source.HoistedCommandListName);
            foreach (var sh in cb.Source.EmittedBakeShaderSections) computeSectionNames.Add(sh.Name);
        }
        foreach (var doc in plan.Graph.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.CustomShader
                    && sec.Statements.OfType<IniAssignmentStmt>().Any(a =>
                        a.LeftTarget.Equals("cs", StringComparison.OrdinalIgnoreCase)
                        && !a.RightRawValue.Trim().Equals("null", StringComparison.OrdinalIgnoreCase)))
                {
                    computeSectionNames.Add(sec.Name);
                }
            }
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<IniSectionNode>();
        foreach (var p in plan.PresentSections) queue.Enqueue(p);
        foreach (var u in plan.UiOverlayShaderSections) queue.Enqueue(u);

        while (queue.Count > 0)
        {
            var sec = queue.Dequeue();
            if (computeSectionNames.Contains(sec.Name)) continue;

            foreach (var st in EnumerateStatements(sec.Statements))
            {
                if (st is IniRunStmt run)
                {
                    var target = run.TargetSection.Trim();
                    if (!computeSectionNames.Contains(target)
                        && visited.Add(target)
                        && sectionByName.TryGetValue(target, out var child))
                    {
                        queue.Enqueue(child);
                    }
                }
                else if (st is IniAssignmentStmt assign)
                {
                    // Skip copy/copy_desc into compute bake outputs.
                    var rhs = assign.RightRawValue.Trim();
                    if (CopySourceRegex.IsMatch(rhs)) continue;

                    CollectResourceRefsFromText(rhs, uiRes);
                }
            }
        }

        return uiRes;
    }

    private static (HashSet<string> DimensionLocked, HashSet<string> AlbedoBakeSources) CollectComputeAndCopyConstraints(
        V4CompiledPlan plan)
    {
        var dimLocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var albedoSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ScanStatements(IEnumerable<IniStmtNode> stmts, bool isAlbedoBakeShader)
        {
            foreach (var st in EnumerateStatements(stmts))
            {
                if (st is not IniAssignmentStmt a) continue;
                var lhs = a.LeftTarget.Trim();
                var rhs = a.RightRawValue.Trim();

                if (CsSrvSlotRegex.IsMatch(lhs))
                {
                    var targetSet = isAlbedoBakeShader ? albedoSources : dimLocked;
                    CollectResourceRefsFromText(rhs, targetSet);
                }
                else if (CopySourceRegex.Match(rhs) is { Success: true } m)
                {
                    // Any texture cloned via copy / copy_desc may dictate a target RWTexture2D's pixel grid.
                    var src = m.Groups["src"].Value.Trim();
                    if (src.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        dimLocked.Add(src);
                    }
                }
            }
        }

        static bool IsAlbedoBakeHelperSection(string name) =>
            name.StartsWith("CustomShader_PbAlbedoBake_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("CommandList_PbAlbedoBake_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("CommandList_PbAlbSetup_", StringComparison.OrdinalIgnoreCase);

        foreach (var doc in plan.Graph.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                ScanStatements(sec.Statements, IsAlbedoBakeHelperSection(sec.Name));
            }
        }

        foreach (var sec in plan.ReachableHelperSections)
        {
            ScanStatements(sec.Statements, IsAlbedoBakeHelperSection(sec.Name));
        }

        ScanStatements(plan.DeferredPreSkinComputeStmts, isAlbedoBakeShader: false);
        foreach (var cb in plan.ComputeBakePlans)
        {
            ScanStatements(cb.Source.HoistedCommandListStatements, isAlbedoBakeShader: false);
            foreach (var sh in cb.Source.EmittedBakeShaderSections)
            {
                ScanStatements(sh.Statements, isAlbedoBakeShader: false);
            }
        }
        foreach (var ob in plan.OffscreenBakePlans)
        {
            foreach (var src in ob.Source.InputSrvResources)
            {
                dimLocked.Add(src);
            }
            ScanStatements(ob.Source.SanitizedCommandListStatements, isAlbedoBakeShader: false);
            foreach (var sh in ob.Source.EmittedBakeShaderSections)
            {
                ScanStatements(sh.Statements, isAlbedoBakeShader: false);
            }
        }

        // If a resource is ONLY used by AlbedoBake (not by arbitrary CS or copy_desc), it is safe to scale with AlbedoBake.
        albedoSources.ExceptWith(dimLocked);
        return (dimLocked, albedoSources);
    }

    private static Dictionary<string, TextureSemanticRole> CollectSemanticRoles(V4CompiledPlan plan)
    {
        var roles = new Dictionary<string, TextureSemanticRole>(StringComparer.OrdinalIgnoreCase);

        void RecordRole(string rawRef, TextureSemanticRole role)
        {
            if (role == TextureSemanticRole.Unknown) return;
            var resName = StripRefPrefix(rawRef);
            if (string.IsNullOrEmpty(resName) || resName.StartsWith(@"Resource\", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!roles.TryGetValue(resName, out var existing))
            {
                roles[resName] = role;
            }
            else if (role == TextureSemanticRole.FaceDiffuse && existing == TextureSemanticRole.Diffuse)
            {
                // Preserve highest visual priority when shared with Face.
                roles[resName] = TextureSemanticRole.FaceDiffuse;
            }
        }

        var helperVisitCache = new HashSet<(string Helper, bool IsFace)>();

        void WalkOps(IReadOnlyList<LoweredDrawOp> ops, bool isFace)
        {
            foreach (var op in ops)
            {
                switch (op)
                {
                    case PbTextureSlotOp pb when pb.TargetResourceRef is not null:
                        RecordRole(pb.TargetResourceRef, RoleFromPbSlot(pb.PbSlotResource, isFace));
                        break;
                    case LegacyTextureSlotOp leg:
                        RecordRole(leg.TargetResourceRef, RoleFromPsSlot(leg.PsSlotNumber, isFace));
                        break;
                    case AssignOp a:
                        var r = RoleFromTargetSlot(a.Target, isFace);
                        if (r != TextureSemanticRole.Unknown) RecordRole(a.ValueExpr, r);
                        break;
                    case IfChainOp ifOp:
                        foreach (var br in ifOp.Branches) WalkOps(br.Body, isFace);
                        break;
                    case BorrowedSo0ScopeOp b:
                        WalkOps(b.Body, isFace);
                        break;
                    case RunOp run when plan.LoweredHelperCommandLists.TryGetValue(run.TargetSection, out var helperOps):
                        if (helperVisitCache.Add((run.TargetSection, isFace)))
                        {
                            WalkOps(helperOps, isFace);
                        }
                        break;
                }
            }
        }

        foreach (var dp in plan.DrawPlans)
        {
            var isFace = dp.TargetPart.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase);
            WalkOps(dp.Operations, isFace);
            foreach (var scope in dp.TextureScopes)
            {
                var scopeFace = isFace || string.Equals(scope.SourcePartId, "Face", StringComparison.OrdinalIgnoreCase);
                foreach (var (slot, resRef) in scope.Bindings)
                {
                    RecordRole(resRef, RoleFromTargetSlot(slot, scopeFace));
                }
            }
        }

        foreach (var pt in plan.PureTexPlans)
        {
            var isFace = pt.TargetPart.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase);
            if (pt.Operations is not null)
            {
                WalkOps(pt.Operations, isFace);
            }
            if (!string.IsNullOrWhiteSpace(pt.TargetSlot) && pt.SourceSection is not null)
            {
                var slotRole = RoleFromTargetSlot(pt.TargetSlot, isFace);
                if (slotRole != TextureSemanticRole.Unknown)
                {
                    foreach (var st in EnumerateStatements(pt.SourceSection.Statements))
                    {
                        if (st is IniAssignmentStmt a
                            && a.LeftTarget.Trim().Equals("this", StringComparison.OrdinalIgnoreCase))
                        {
                            RecordRole(a.RightRawValue, slotRole);
                        }
                    }
                }
            }
        }

        return roles;
    }

    private static TextureSemanticRole RoleFromPbSlot(string pbSlot, bool isFace)
    {
        if (pbSlot.EndsWith(@"\Diffuse", StringComparison.OrdinalIgnoreCase))
            return isFace ? TextureSemanticRole.FaceDiffuse : TextureSemanticRole.Diffuse;
        if (pbSlot.EndsWith(@"\NormalMap", StringComparison.OrdinalIgnoreCase))
            return TextureSemanticRole.NormalMap;
        if (pbSlot.EndsWith(@"\LightMap", StringComparison.OrdinalIgnoreCase))
            return TextureSemanticRole.LightMap;
        if (pbSlot.EndsWith(@"\MaterialMap", StringComparison.OrdinalIgnoreCase))
            return TextureSemanticRole.MaterialMap;
        if (pbSlot.EndsWith(@"\GlowMap", StringComparison.OrdinalIgnoreCase))
            return TextureSemanticRole.GlowMap;
        if (pbSlot.EndsWith(@"\FXMap", StringComparison.OrdinalIgnoreCase))
            return TextureSemanticRole.FxMask;
        return TextureSemanticRole.Unknown;
    }

    private static TextureSemanticRole RoleFromPsSlot(int slot, bool isFace) => slot switch
    {
        3 => isFace ? TextureSemanticRole.FaceDiffuse : TextureSemanticRole.Diffuse,
        4 => TextureSemanticRole.NormalMap,
        5 => TextureSemanticRole.LightMap,
        6 => TextureSemanticRole.MaterialMap,
        7 => TextureSemanticRole.GlowMap,
        >= 10 and <= 119 => TextureSemanticRole.FxMask,
        _ => TextureSemanticRole.Unknown
    };

    private static TextureSemanticRole RoleFromTargetSlot(string target, bool isFace)
    {
        var t = target.Trim();
        var pb = RoleFromPbSlot(t, isFace);
        if (pb != TextureSemanticRole.Unknown) return pb;

        if (t.Equals("Diffuse", StringComparison.OrdinalIgnoreCase))
            return isFace ? TextureSemanticRole.FaceDiffuse : TextureSemanticRole.Diffuse;
        if (t.Equals("NormalMap", StringComparison.OrdinalIgnoreCase)) return TextureSemanticRole.NormalMap;
        if (t.Equals("LightMap", StringComparison.OrdinalIgnoreCase)) return TextureSemanticRole.LightMap;
        if (t.Equals("MaterialMap", StringComparison.OrdinalIgnoreCase)) return TextureSemanticRole.MaterialMap;
        if (t.Equals("GlowMap", StringComparison.OrdinalIgnoreCase)) return TextureSemanticRole.GlowMap;
        if (t.Equals("FXMap", StringComparison.OrdinalIgnoreCase)) return TextureSemanticRole.FxMask;

        if (t.StartsWith("ps-t", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(t[4..], out var psSlot))
        {
            return RoleFromPsSlot(psSlot, isFace);
        }

        return TextureSemanticRole.Unknown;
    }

    private static TextureSemanticRole InferFallbackRoleFromName(string resName, string vfsPath)
    {
        var combined = resName + " " + Path.GetFileNameWithoutExtension(vfsPath);
        if (combined.Contains("NormalMap", StringComparison.OrdinalIgnoreCase)) return TextureSemanticRole.NormalMap;
        if (combined.Contains("LightMap", StringComparison.OrdinalIgnoreCase)) return TextureSemanticRole.LightMap;
        if (combined.Contains("MaterialMap", StringComparison.OrdinalIgnoreCase)) return TextureSemanticRole.MaterialMap;
        if (combined.Contains("GlowMap", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("WengineFx", StringComparison.OrdinalIgnoreCase)) return TextureSemanticRole.GlowMap;
        if (combined.Contains("FXMap", StringComparison.OrdinalIgnoreCase)) return TextureSemanticRole.FxMask;
        if (combined.Contains("Face", StringComparison.OrdinalIgnoreCase)
            && combined.Contains("Diffuse", StringComparison.OrdinalIgnoreCase)) return TextureSemanticRole.FaceDiffuse;
        if (combined.Contains("Diffuse", StringComparison.OrdinalIgnoreCase)) return TextureSemanticRole.Diffuse;
        return TextureSemanticRole.Unknown;
    }

    private static string StripRefPrefix(string expr)
    {
        var s = expr.Trim();
        if (s.StartsWith("ref ", StringComparison.OrdinalIgnoreCase))
        {
            s = s[4..].Trim();
        }
        var spaceIdx = s.IndexOfAny([' ', '\t', ';']);
        return spaceIdx >= 0 ? s[..spaceIdx] : s;
    }

    private static void CollectResourceRefsFromText(string text, HashSet<string> sink)
    {
        foreach (Match m in ResourceTokenRegex.Matches(text))
        {
            var token = m.Groups[1].Value;
            if (!token.StartsWith(@"Resource\", StringComparison.OrdinalIgnoreCase))
            {
                sink.Add(token);
            }
        }
    }

    private static IEnumerable<IniStmtNode> EnumerateStatements(IEnumerable<IniStmtNode> stmts)
    {
        foreach (var st in stmts)
        {
            yield return st;
            if (st is IniIfChainStmt ifStmt)
            {
                foreach (var br in ifStmt.Branches)
                {
                    foreach (var child in EnumerateStatements(br.Body))
                    {
                        yield return child;
                    }
                }
            }
        }
    }
}
