using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;

namespace ProjectBunny.Core.Services.ConverterV4.Reflection;

internal sealed record HlslPackageFlowContext(
    HashSet<string> TaintedGameResources,
    HashSet<string> CallerTaintedCustomShaders,
    HashSet<string> IbConsumedResources,
    HashSet<string>? VsT0CapturedResources = null,
    HashSet<string>? VsT0ReboundResources = null,
    HashSet<string>? NonBoneTaintedGameResources = null,
    HashSet<string>? CallerNonBoneTaintedCustomShaders = null,
    HashSet<string>? CbCapturedResources = null,
    HashSet<string>? CbWrittenBackResources = null,
    HashSet<string>? NonCbTaintedGameResources = null,
    Dictionary<string, Dictionary<string, HashSet<string>>>? CallerBoundSlotsByShader = null,
    HashSet<string>? AssembledBoneBuffers = null,
    Dictionary<string, List<string>>? AssembledBoneInputSourcesByBuffer = null);

internal static class HlslSemanticClassifier
{
    // Only game graphics pipeline registers (vs/ps/gs/hs/ds cb* or low SRV slots t0..t31, plus DX11 G-Buffer/depth targets o0..o7/oD)
    // are live game state; cs-t* and cs-u* are Mod compute scratch/output slots (e.g. `ResourcePosRW = ref cs-u5`),
    // and high graphics SRV slots (t32..t127, e.g. `ps-t80`/`ps-t81` cross-mod roster interop or `ps-t100` 2D UI texture backup)
    // are 3DMigoto/ZZMI mod-private slots rather than live DX11 game engine bindings.
    private static readonly Regex GameGraphicsRegisterSlotRegex = new(
        @"^(?:(?:vs|ps|gs|hs|ds)-(?:cb\d+|t(?:[0-2]?\d|3[01]))|o[0-7]|oD)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GameGraphicsCBufferSlotRegex = new(
        @"^(?:vs|ps|gs|hs|ds)-cb\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static HashSet<string> CollectGameCapturedResources(IEnumerable<IniDocumentNode> docs) =>
        CollectPackageFlowContext(docs).TaintedGameResources;

    public static HlslPackageFlowContext CollectPackageFlowContext(IEnumerable<IniDocumentNode> docs)
    {
        var docList = docs.ToList();
        var tainted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nonBoneTainted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nonCbTainted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cbCaptured = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vsT0Captured = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vsT0Rebound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var writtenBackToGameCb = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ibConsumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resourceAliasEdges = new List<(string Lhs, string Rhs)>();

        foreach (var doc in docList)
        {
            foreach (var sec in doc.Sections)
            {
                foreach (var a in CollectAllAssignments(sec.Statements))
                {
                    if (a.Phase == IniStmtPhase.Post) continue;
                    var lhs = a.LeftTarget.Trim();
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && GameGraphicsRegisterSlotRegex.IsMatch(rhs))
                    {
                        tainted.Add(lhs);
                        if (rhs.Equals("vs-t0", StringComparison.OrdinalIgnoreCase))
                        {
                            vsT0Captured.Add(lhs);
                        }
                        else
                        {
                            nonBoneTainted.Add(lhs);
                        }

                        if (GameGraphicsCBufferSlotRegex.IsMatch(rhs))
                        {
                            cbCaptured.Add(lhs);
                        }
                        else
                        {
                            nonCbTainted.Add(lhs);
                        }
                    }
                    else if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                             && rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                             && a.Modifier is IniBindModifier.Copy or IniBindModifier.Ref)
                    {
                        resourceAliasEdges.Add((lhs, rhs));
                    }
                    else if (lhs.Equals("vs-t0", StringComparison.OrdinalIgnoreCase)
                             && rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        vsT0Rebound.Add(rhs);
                    }
                    else if (GameGraphicsCBufferSlotRegex.IsMatch(lhs)
                             && rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        writtenBackToGameCb.Add(rhs);
                    }
                    else if (lhs.Equals("ib", StringComparison.OrdinalIgnoreCase)
                             && rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        ibConsumed.Add(rhs);
                    }
                }
            }
        }

        // Propagate game-register taint through resource-to-resource `copy` / `ref` aliases
        // (e.g. `ResourceNormal = ref o3` -> `ResourceNormalCopy = copy ResourceNormal`).
        var taintPropagated = true;
        while (taintPropagated)
        {
            taintPropagated = false;
            foreach (var (lhs, rhs) in resourceAliasEdges)
            {
                if (tainted.Contains(rhs) && tainted.Add(lhs))
                {
                    taintPropagated = true;
                }
                if (nonBoneTainted.Contains(rhs) && nonBoneTainted.Add(lhs))
                {
                    taintPropagated = true;
                }
                if (nonCbTainted.Contains(rhs) && nonCbTainted.Add(lhs))
                {
                    taintPropagated = true;
                }
                if (cbCaptured.Contains(rhs) && cbCaptured.Add(lhs))
                {
                    taintPropagated = true;
                }
                if (vsT0Captured.Contains(rhs) && vsT0Captured.Add(lhs))
                {
                    taintPropagated = true;
                }
            }
        }

        // Any CustomShader that writes a UAV resource subsequently injected into `vs-cb*`/`ps-cb*`,
        // or is invoked from a CommandList while a `cs-t*`/`cs-cb*` slot holds a tainted game resource, is coupled to game CBs.
        var callerTaintedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var callerNonBoneTaintedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var callerBoundSlotsByShader = new Dictionary<string, Dictionary<string, HashSet<string>>>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in docList)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.CustomShader)
                {
                    foreach (var a in CollectPreExecutionAssignments(sec.Statements))
                    {
                        var lhs = a.LeftTarget.Trim();
                        var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                        if ((lhs.StartsWith("cs-u", StringComparison.OrdinalIgnoreCase)
                             || lhs.StartsWith("ps-u", StringComparison.OrdinalIgnoreCase))
                            && writtenBackToGameCb.Contains(rhs))
                        {
                            callerTaintedShaders.Add(sec.Name);
                            callerNonBoneTaintedShaders.Add(sec.Name);
                        }
                    }
                }

                ScanCallerTaintedRuns(sec.Statements, tainted, writtenBackToGameCb, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), callerTaintedShaders, ignoreVsT0: false, callerBoundSlotsByShader);
                ScanCallerTaintedRuns(sec.Statements, nonBoneTainted, writtenBackToGameCb, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), callerNonBoneTaintedShaders, ignoreVsT0: true, recordSlotsByShader: null);
            }
        }

        // Pass 2: Identify multi-source bone palette assembly outputs (any UAV written by a CustomShader whose
        // effective cs-t* bindings — from the shader section itself or its callers — reference >= 2 distinct
        // vs-t0-captured bone buffers). Propagate through copy/ref aliases.
        var assembledBoneBuffers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assembledBoneInputSourcesByBuffer = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (vsT0Captured.Count >= 2)
        {
            foreach (var doc in docList)
            {
                foreach (var sec in doc.Sections)
                {
                    if (sec.Kind != IniSectionKind.CustomShader) continue;
                    var mergedSlots = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var a in CollectPreExecutionAssignments(sec.Statements))
                    {
                        var lhs = a.LeftTarget.Trim().ToLowerInvariant();
                        if (lhs.StartsWith("cs-t", StringComparison.Ordinal) || lhs.StartsWith("cs-u", StringComparison.Ordinal))
                        {
                            var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                            if (!rhs.Equals("null", StringComparison.OrdinalIgnoreCase))
                            {
                                if (!mergedSlots.TryGetValue(lhs, out var set))
                                {
                                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                    mergedSlots[lhs] = set;
                                }
                                set.Add(rhs);
                            }
                        }
                    }

                    if (callerBoundSlotsByShader.TryGetValue(sec.Name, out var callerSlots))
                    {
                        foreach (var (slot, vals) in callerSlots)
                        {
                            if (slot.StartsWith("cs-t", StringComparison.Ordinal) || slot.StartsWith("cs-u", StringComparison.Ordinal))
                            {
                                if (!mergedSlots.TryGetValue(slot, out var set))
                                {
                                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                    mergedSlots[slot] = set;
                                }
                                set.UnionWith(vals);
                            }
                        }
                    }

                    var distinctBoneInputs = mergedSlots
                        .Where(kv => kv.Key.StartsWith("cs-t", StringComparison.Ordinal) && uint.TryParse(kv.Key[4..], out _))
                        .OrderBy(kv => uint.Parse(kv.Key[4..]))
                        .SelectMany(kv => kv.Value)
                        .Where(vsT0Captured.Contains)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (distinctBoneInputs.Count >= 2)
                    {
                        foreach (var (slot, vals) in mergedSlots)
                        {
                            if (!slot.StartsWith("cs-u", StringComparison.Ordinal)) continue;
                            foreach (var uavRes in vals)
                            {
                                if (uavRes.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                                {
                                    assembledBoneBuffers.Add(uavRes);
                                    assembledBoneInputSourcesByBuffer[uavRes] = distinctBoneInputs;
                                }
                            }
                        }
                    }
                }
            }

            var assembledPropagated = true;
            while (assembledPropagated)
            {
                assembledPropagated = false;
                foreach (var (lhs, rhs) in resourceAliasEdges)
                {
                    if (assembledBoneBuffers.Contains(rhs) && assembledBoneBuffers.Add(lhs))
                    {
                        if (assembledBoneInputSourcesByBuffer.TryGetValue(rhs, out var srcList))
                        {
                            assembledBoneInputSourcesByBuffer[lhs] = srcList;
                        }
                        assembledPropagated = true;
                    }
                }
            }
        }

        foreach (var cbRes in writtenBackToGameCb)
        {
            tainted.Add(cbRes);
            nonBoneTainted.Add(cbRes);
        }

        return new HlslPackageFlowContext(
            tainted,
            callerTaintedShaders,
            ibConsumed,
            vsT0Captured,
            vsT0Rebound,
            nonBoneTainted,
            callerNonBoneTaintedShaders,
            cbCaptured,
            writtenBackToGameCb,
            nonCbTainted,
            callerBoundSlotsByShader,
            assembledBoneBuffers,
            assembledBoneInputSourcesByBuffer);
    }

    private static void ScanCallerTaintedRuns(
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> taintedResources,
        HashSet<string> writtenBackToGameCb,
        Dictionary<string, string> activeComputeSlots,
        HashSet<string> callerTaintedShaders,
        bool ignoreVsT0,
        Dictionary<string, Dictionary<string, HashSet<string>>>? recordSlotsByShader = null)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case IniAssignmentStmt a when a.Phase != IniStmtPhase.Post:
                {
                    var lhs = a.LeftTarget.Trim().ToLowerInvariant();
                    if (lhs.StartsWith("cs-t", StringComparison.Ordinal)
                        || lhs.StartsWith("cs-cb", StringComparison.Ordinal)
                        || lhs.StartsWith("cs-u", StringComparison.Ordinal)
                        || lhs.StartsWith("ps-t", StringComparison.Ordinal)
                        || lhs.StartsWith("ps-cb", StringComparison.Ordinal)
                        || lhs.StartsWith("ps-u", StringComparison.Ordinal)
                        || lhs.StartsWith("gs-u", StringComparison.Ordinal)
                        || lhs.StartsWith("vs-t", StringComparison.Ordinal)
                        || lhs.StartsWith("vs-cb", StringComparison.Ordinal)
                        || (lhs.Length >= 2 && lhs[0] == 'u' && char.IsAsciiDigit(lhs[1]))
                        || (lhs.Length == 2 && lhs[0] == 'o' && char.IsAsciiDigit(lhs[1])))
                    {
                        var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                        if (rhs.Equals("null", StringComparison.OrdinalIgnoreCase))
                        {
                            activeComputeSlots.Remove(lhs);
                        }
                        else
                        {
                            activeComputeSlots[lhs] = rhs;
                        }
                    }
                    break;
                }
                case IniRunStmt r when r.TargetSection.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase):
                {
                    if (recordSlotsByShader is not null && activeComputeSlots.Count > 0)
                    {
                        if (!recordSlotsByShader.TryGetValue(r.TargetSection, out var shaderSlotMap))
                        {
                            shaderSlotMap = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                            recordSlotsByShader[r.TargetSection] = shaderSlotMap;
                        }
                        foreach (var (slot, val) in activeComputeSlots)
                        {
                            if (!shaderSlotMap.TryGetValue(slot, out var set))
                            {
                                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                shaderSlotMap[slot] = set;
                            }
                            set.Add(val);
                        }
                    }

                    if (activeComputeSlots.Values.Any(v =>
                            (GameGraphicsRegisterSlotRegex.IsMatch(v) && !(ignoreVsT0 && v.Equals("vs-t0", StringComparison.OrdinalIgnoreCase)))
                            || taintedResources.Contains(v)
                            || writtenBackToGameCb.Contains(v)))
                    {
                        callerTaintedShaders.Add(r.TargetSection);
                    }
                    break;
                }
                case IniIfChainStmt ic:
                {
                    foreach (var br in ic.Branches)
                    {
                        var branchSlots = new Dictionary<string, string>(activeComputeSlots, StringComparer.OrdinalIgnoreCase);
                        ScanCallerTaintedRuns(br.Body, taintedResources, writtenBackToGameCb, branchSlots, callerTaintedShaders, ignoreVsT0, recordSlotsByShader);
                    }
                    break;
                }
            }
        }
    }

    public static ClassifiedCustomShaderInfo? TryClassifySection(
        ModSourceVfs vfs,
        IniDocumentNode doc,
        IniSectionNode section,
        Dictionary<(string VfsPath, HlslStageKind Stage), HlslStageReflection>? stageCache = null,
        Dictionary<(string VfsPath, HlslStageKind Stage), DxcSm6CompileResult>? sm6Cache = null,
        IReadOnlySet<string>? gameCapturedResources = null,
        bool verifySm6WithDxc = true,
        HlslPackageFlowContext? flowContext = null)
    {
        if (section.Kind != IniSectionKind.CustomShader)
        {
            return null;
        }

        var taintedResources = flowContext?.TaintedGameResources ?? gameCapturedResources ?? CollectGameCapturedResources([doc]);
        var assignments = CollectAllAssignments(section.Statements);
        var preAssignments = CollectPreExecutionAssignments(section.Statements);
        var stageBindings = new List<(HlslStageKind Stage, string RawPath)>();

        foreach (var a in assignments)
        {
            var key = a.LeftTarget.ToLowerInvariant();
            var val = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
            if (string.IsNullOrEmpty(val) || val.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            HlslStageKind? stage = key switch
            {
                "vs" => HlslStageKind.Vertex,
                "ps" => HlslStageKind.Pixel,
                "cs" => HlslStageKind.Compute,
                "gs" => HlslStageKind.Geometry,
                "hs" => HlslStageKind.Hull,
                "ds" => HlslStageKind.Domain,
                _ => null
            };
            if (stage is not null)
            {
                stageBindings.Add((stage.Value, val));
            }
        }

        if (stageBindings.Count == 0)
        {
            return null;
        }

        var reflections = new List<HlslStageReflection>(stageBindings.Count);
        var resolvedStageFiles = new List<(HlslStageKind Stage, string? VfsPath, bool IsBinary)>(stageBindings.Count);

        foreach (var (stage, rawPath) in stageBindings)
        {
            var vfsPath = vfs.ResolvePath(doc.BaseDirPosix, rawPath);
            if (vfsPath is null || !vfs.HasBytes(vfsPath))
            {
                reflections.Add(new HlslStageReflection(
                    stage, "main", rawPath,
                    CompileSucceeded: false,
                    CompileError: $"Missing shader file in package: {rawPath}",
                    ThreadGroupSize: (0, 0, 0),
                    InputParameterCount: 0,
                    OutputParameterCount: 0,
                    OutputSemantics: [],
                    BoundResources: [],
                    ConstantBuffers: []));
                resolvedStageFiles.Add((stage, null, false));
                continue;
            }

            var bytes = vfs.ReadBytes(vfsPath);
            var isBinary = vfsPath.EndsWith(".cso", StringComparison.OrdinalIgnoreCase)
                || vfsPath.EndsWith(".dxbc", StringComparison.OrdinalIgnoreCase)
                || (bytes.Length >= 4 && bytes[0] == 'D' && bytes[1] == 'X' && bytes[2] == 'B' && bytes[3] == 'C');
            resolvedStageFiles.Add((stage, vfsPath, isBinary));

            var cacheKey = (vfsPath.ToLowerInvariant(), stage);
            if (stageCache is not null && stageCache.TryGetValue(cacheKey, out var cachedRefl))
            {
                reflections.Add(cachedRefl);
                continue;
            }

            var shaderDir = Dx11IniSyntax.GetPosixParent(vfsPath);
            HlslStageReflection refl = isBinary
                ? D3dCompilerInterop.ReflectPrecompiledDxbc(bytes, vfsPath, stage)
                : D3dCompilerInterop.CompileAndReflect(
                    bytes,
                    vfsPath,
                    stage,
                    entryPoint: "main",
                    includeResolver: incRel =>
                    {
                        var resolvedInc = vfs.ResolvePath(shaderDir, incRel) ?? vfs.ResolvePath(doc.BaseDirPosix, incRel);
                        return resolvedInc is not null && vfs.HasBytes(resolvedInc) ? vfs.ReadBytes(resolvedInc) : null;
                    });

            if (stageCache is not null)
            {
                stageCache[cacheKey] = refl;
            }
            reflections.Add(refl);
        }

        var readCbs = reflections
            .SelectMany(r => r.BoundResources)
            .Where(b => b.Kind == HlslResourceKind.ConstantBuffer)
            .Select(b => b.BindPoint)
            .Distinct()
            .OrderBy(x => x)
            .ToList();

        var readSrvs = reflections
            .SelectMany(r => r.BoundResources)
            .Where(b => b.Kind is HlslResourceKind.Texture or HlslResourceKind.Structured or HlslResourceKind.ByteAddress)
            .Select(b => b.BindPoint)
            .Distinct()
            .OrderBy(x => x)
            .ToList();

        var writtenUavs = reflections
            .SelectMany(r => r.BoundResources)
            .Where(b => b.Kind is HlslResourceKind.UavRwTyped
                or HlslResourceKind.UavRwStructured
                or HlslResourceKind.UavRwByteAddress
                or HlslResourceKind.UavAppendStructured
                or HlslResourceKind.UavConsumeStructured
                or HlslResourceKind.UavRwStructuredWithCounter)
            .Select(b => b.BindPoint)
            .Distinct()
            .OrderBy(x => x)
            .ToList();

        var readsIniParams = readSrvs.Contains(120u);
        var targetsBackbuffer = preAssignments.Any(a =>
        {
            if (!a.LeftTarget.Equals("o0", StringComparison.OrdinalIgnoreCase)) return false;
            var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
            return rhs.Equals("bb", StringComparison.OrdinalIgnoreCase)
                || rhs.EndsWith(" bb", StringComparison.OrdinalIgnoreCase)
                || rhs.EndsWith("\tbb", StringComparison.OrdinalIgnoreCase);
        });

        var targetsModRenderTargets = preAssignments.Any(a =>
            a.LeftTarget.Length == 2
            && (a.LeftTarget[0] is 'o' or 'O')
            && char.IsAsciiDigit(a.LeftTarget[1])
            && (a.CleanTargetExpr ?? a.RightRawValue).StartsWith("Resource", StringComparison.OrdinalIgnoreCase));

        if (reflections.Any(r => !r.CompileSucceeded))
        {
            var err = string.Join(" | ", reflections.Where(r => !r.CompileSucceeded).Select(r => $"{r.Stage}:{r.CompileError}"));
            return new ClassifiedCustomShaderInfo(
                section.Name, doc.SourcePath, HlslSemanticCategory.CompileFailed, err,
                reflections, readsIniParams, readCbs, readSrvs, writtenUavs, targetsBackbuffer);
        }

        if (reflections.Any(r => r.Stage == HlslStageKind.Geometry)
            && !(targetsBackbuffer
                 && reflections.Any(r => r.Stage == HlslStageKind.Vertex)
                 && reflections.Any(r => r.Stage == HlslStageKind.Pixel)
                 && readCbs.All(cb => cb > 13)))
        {
            return new ClassifiedCustomShaderInfo(
                section.Name, doc.SourcePath, HlslSemanticCategory.GeometryStageEffect,
                "Uses Geometry Shader stage (GS particles / text printer)",
                reflections, readsIniParams, readCbs, readSrvs, writtenUavs, targetsBackbuffer);
        }

        var modBoundCbSlots = new HashSet<uint>();
        foreach (var a in preAssignments)
        {
            var k = a.LeftTarget.ToLowerInvariant();
            foreach (var prefix in new[] { "vs-cb", "ps-cb", "cs-cb", "gs-cb" })
            {
                if (k.StartsWith(prefix, StringComparison.Ordinal) && uint.TryParse(k[prefix.Length..], out var slot))
                {
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && !taintedResources.Contains(rhs))
                    {
                        modBoundCbSlots.Add(slot);
                    }
                }
            }
        }

        var csRefl = reflections.FirstOrDefault(r => r.Stage == HlslStageKind.Compute);
        var unboundGameCbs = readCbs.Where(cb => cb <= 13 && !modBoundCbSlots.Contains(cb)).ToList();

        // Only inspect pre-draw / pre-dispatch slot assignments (`preAssignments`) so post-draw slot restores
        // without the explicit `post` keyword (e.g. `draw = 6, 0` followed by `ps-t34 = ref ResourceBackup34`)
        // never clobber the active pre-draw resource bindings.
        var preBoundBySlot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in preAssignments)
        {
            var lhs = a.LeftTarget.Trim().ToLowerInvariant();
            if (lhs.StartsWith("vs-t", StringComparison.Ordinal)
                || lhs.StartsWith("ps-t", StringComparison.Ordinal)
                || lhs.StartsWith("cs-t", StringComparison.Ordinal)
                || lhs.StartsWith("vs-cb", StringComparison.Ordinal)
                || lhs.StartsWith("ps-cb", StringComparison.Ordinal)
                || lhs.StartsWith("cs-cb", StringComparison.Ordinal)
                || lhs.StartsWith("cs-u", StringComparison.Ordinal)
                || lhs.StartsWith("ps-u", StringComparison.Ordinal))
            {
                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                preBoundBySlot[lhs] = rhs;
            }
        }

        // Merge pre-execution slot bindings inside this CustomShader with caller-bound slots from CommandLists.
        var effectiveBoundBySlot = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (slot, rhs) in preBoundBySlot)
        {
            effectiveBoundBySlot[slot] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rhs };
        }
        if (flowContext?.CallerBoundSlotsByShader is not null
            && flowContext.CallerBoundSlotsByShader.TryGetValue(section.Name, out var callerSlotBindings))
        {
            foreach (var (slot, vals) in callerSlotBindings)
            {
                if (!effectiveBoundBySlot.TryGetValue(slot, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    effectiveBoundBySlot[slot] = set;
                }
                set.UnionWith(vals);
            }
        }

        var assembledBoneBuffers = flowContext?.AssembledBoneBuffers;
        var consumesAssembledBoneBuffer = assembledBoneBuffers is { Count: > 0 }
            && effectiveBoundBySlot.Any(kv =>
                kv.Key.StartsWith("cs-t", StringComparison.OrdinalIgnoreCase)
                && kv.Value.Any(assembledBoneBuffers.Contains));

        if (csRefl is not null && unboundGameCbs.Count == 0 && !consumesAssembledBoneBuffer)
        {
            var uavs = csRefl.BoundResources
                .Where(b => b.Kind is HlslResourceKind.UavRwTyped
                    or HlslResourceKind.UavRwStructured
                    or HlslResourceKind.UavRwByteAddress
                    or HlslResourceKind.UavAppendStructured
                    or HlslResourceKind.UavConsumeStructured
                    or HlslResourceKind.UavRwStructuredWithCounter)
                .ToList();
            var srvs = csRefl.BoundResources
                .Where(b => b.BindPoint != 120
                    && b.Kind is HlslResourceKind.Texture or HlslResourceKind.Structured or HlslResourceKind.ByteAddress)
                .ToList();

            var has40ByteStructuredUav = uavs.Any(u =>
                u.Kind == HlslResourceKind.UavRwStructured && u.NumSamplesOrStride == 40);
            var hasFloat4TypedSrv0 = srvs.Any(s =>
                s.BindPoint == 0 && s.Kind == HlslResourceKind.Texture && s.Dimension == HlslSrvDimension.Buffer);
            var hasStructuredPosAndBlend = srvs.Count(s =>
                s.Kind == HlslResourceKind.Structured && s.NumSamplesOrStride is 16 or 24 or 32 or 40) >= 2;

            if (has40ByteStructuredUav && hasFloat4TypedSrv0 && hasStructuredPosAndBlend)
            {
                return new ClassifiedCustomShaderInfo(
                    section.Name, doc.SourcePath, HlslSemanticCategory.CustomLbsSkinning,
                    "DX11 custom LBS bone-matrix skinning CS (40B vertex output)",
                    reflections, readsIniParams, readCbs, readSrvs, writtenUavs, targetsBackbuffer);
            }
        }

        string? capturedGameSource = null;
        foreach (var (_, rhs) in preBoundBySlot)
        {
            if (GameGraphicsRegisterSlotRegex.IsMatch(rhs))
            {
                capturedGameSource = rhs;
                break;
            }
            if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && taintedResources.Contains(rhs))
            {
                capturedGameSource = rhs;
                break;
            }
        }

        var isCallerTainted = flowContext?.CallerTaintedCustomShaders.Contains(section.Name) == true;
        var isCallerNonBoneTainted = flowContext?.CallerNonBoneTaintedCustomShaders?.Contains(section.Name) == true;
        var vsT0Captured = flowContext?.VsT0CapturedResources;
        var vsT0Rebound = flowContext?.VsT0ReboundResources;
        var nonBoneTainted = flowContext?.NonBoneTaintedGameResources;

        // Detect multi-part bone-palette assembly Compute Shaders:
        // Pure compute stage reading zero game ConstantBuffers and zero non-vs-t0 game registers,
        // consuming >= 2 distinct vs-t0-captured bone buffers on Buffer SRV slots and writing a Buffer UAV
        // (merged bone palette) for downstream merged-skeleton LBS skinning.
        var isBonePaletteAssembleCs = false;
        if (csRefl is not null
            && reflections.All(r => r.Stage == HlslStageKind.Compute)
            && unboundGameCbs.Count == 0
            && !isCallerNonBoneTainted
            && vsT0Captured is { Count: >= 2 })
        {
            var hasNonBoneGameSource = false;
            var distinctVsT0BoneInputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var writesBoneBufferUav = false;

            foreach (var (slot, vals) in effectiveBoundBySlot)
            {
                foreach (var rhs in vals)
                {
                    if (GameGraphicsRegisterSlotRegex.IsMatch(rhs)
                        && !rhs.Equals("vs-t0", StringComparison.OrdinalIgnoreCase))
                    {
                        hasNonBoneGameSource = true;
                        break;
                    }
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && nonBoneTainted is not null
                        && nonBoneTainted.Contains(rhs))
                    {
                        hasNonBoneGameSource = true;
                        break;
                    }

                    if (slot.StartsWith("cs-t", StringComparison.Ordinal)
                        && uint.TryParse(slot[4..], out var tSlot)
                        && vsT0Captured.Contains(rhs)
                        && csRefl.BoundResources.Any(b =>
                            b.BindPoint == tSlot
                            && (b.Kind is HlslResourceKind.Structured or HlslResourceKind.ByteAddress
                                || (b.Kind == HlslResourceKind.Texture && b.Dimension == HlslSrvDimension.Buffer))))
                    {
                        distinctVsT0BoneInputs.Add(rhs);
                    }
                    else if (slot.StartsWith("cs-u", StringComparison.Ordinal)
                             && uint.TryParse(slot[4..], out var uSlot)
                             && rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                             && csRefl.BoundResources.Any(b =>
                                 b.BindPoint == uSlot
                                 && (b.Kind is HlslResourceKind.UavRwStructured or HlslResourceKind.UavRwByteAddress
                                     || (b.Kind == HlslResourceKind.UavRwTyped && b.Dimension == HlslSrvDimension.Buffer))))
                    {
                        writesBoneBufferUav = true;
                    }
                }
                if (hasNonBoneGameSource) break;
            }

            isBonePaletteAssembleCs = !hasNonBoneGameSource && distinctVsT0BoneInputs.Count >= 2 && writesBoneBufferUav;
        }

        // Detect merged-skeleton custom LBS skinning Compute Shaders:
        // Pure compute stage consuming an assembled multi-part bone buffer UAV on a Buffer SRV slot,
        // plus >= 2 other Buffer SRVs (Position + Blend), writing a Buffer UAV (skinned vertex output).
        var isMergedSkeletonLbsCs = false;
        if (!isBonePaletteAssembleCs
            && csRefl is not null
            && reflections.All(r => r.Stage == HlslStageKind.Compute)
            && unboundGameCbs.Count == 0
            && !isCallerNonBoneTainted
            && consumesAssembledBoneBuffer
            && assembledBoneBuffers is { Count: > 0 })
        {
            var hasNonBoneGameSource = false;
            var boneSrvSlots = new HashSet<uint>();
            var writesVertexBufferUav = false;

            foreach (var (slot, vals) in effectiveBoundBySlot)
            {
                foreach (var rhs in vals)
                {
                    if (GameGraphicsRegisterSlotRegex.IsMatch(rhs)
                        && !rhs.Equals("vs-t0", StringComparison.OrdinalIgnoreCase))
                    {
                        hasNonBoneGameSource = true;
                        break;
                    }
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && nonBoneTainted is not null
                        && nonBoneTainted.Contains(rhs))
                    {
                        hasNonBoneGameSource = true;
                        break;
                    }

                    if (slot.StartsWith("cs-t", StringComparison.Ordinal)
                        && uint.TryParse(slot[4..], out var tSlot)
                        && assembledBoneBuffers.Contains(rhs)
                        && csRefl.BoundResources.Any(b =>
                            b.BindPoint == tSlot
                            && (b.Kind is HlslResourceKind.Structured or HlslResourceKind.ByteAddress
                                || (b.Kind == HlslResourceKind.Texture && b.Dimension == HlslSrvDimension.Buffer))))
                    {
                        boneSrvSlots.Add(tSlot);
                    }
                    else if (slot.StartsWith("cs-u", StringComparison.Ordinal)
                             && uint.TryParse(slot[4..], out var uSlot)
                             && rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                             && csRefl.BoundResources.Any(b =>
                                 b.BindPoint == uSlot
                                 && (b.Kind is HlslResourceKind.UavRwStructured or HlslResourceKind.UavRwByteAddress
                                     || (b.Kind == HlslResourceKind.UavRwTyped && b.Dimension == HlslSrvDimension.Buffer))))
                    {
                        writesVertexBufferUav = true;
                    }
                }
                if (hasNonBoneGameSource) break;
            }

            var otherBufferSrvCount = csRefl.BoundResources.Count(b =>
                b.BindPoint != 120
                && !boneSrvSlots.Contains(b.BindPoint)
                && (b.Kind is HlslResourceKind.Structured or HlslResourceKind.ByteAddress
                    || (b.Kind == HlslResourceKind.Texture && b.Dimension == HlslSrvDimension.Buffer)));

            isMergedSkeletonLbsCs = !hasNonBoneGameSource && boneSrvSlots.Count >= 1 && otherBufferSrvCount >= 2 && writesVertexBufferUav;
        }

        // Detect DX11 `DRAW_TYPE == 1` vs-t0 bone-palette rewrite Compute Shaders:
        // Pure compute stage reading zero game ConstantBuffers and zero non-vs-t0 game registers,
        // taking a Buffer<float4> bound to a vs-t0-captured resource and writing an RWBuffer<float4>
        // that is rebound to vs-t0 for skinning. These are lowered in DX12 via PreSkin bone-format bridges.
        var isBonePaletteRewriteCs = false;
        if (!isBonePaletteAssembleCs
            && !isMergedSkeletonLbsCs
            && csRefl is not null
            && reflections.All(r => r.Stage == HlslStageKind.Compute)
            && unboundGameCbs.Count == 0
            && !isCallerNonBoneTainted
            && vsT0Captured is { Count: > 0 }
            && vsT0Rebound is { Count: > 0 })
        {
            var hasNonBoneGameSource = false;
            var readsVsT0TypedBuffer = false;
            var writesVsT0TypedUav = false;

            foreach (var (slot, rhs) in preBoundBySlot)
            {
                if (GameGraphicsRegisterSlotRegex.IsMatch(rhs)
                    && !rhs.Equals("vs-t0", StringComparison.OrdinalIgnoreCase))
                {
                    hasNonBoneGameSource = true;
                    break;
                }
                if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                    && nonBoneTainted is not null
                    && nonBoneTainted.Contains(rhs))
                {
                    hasNonBoneGameSource = true;
                    break;
                }

                if (slot.StartsWith("cs-t", StringComparison.Ordinal)
                    && uint.TryParse(slot[4..], out var tSlot)
                    && (rhs.Equals("vs-t0", StringComparison.OrdinalIgnoreCase) || vsT0Captured.Contains(rhs)))
                {
                    if (csRefl.BoundResources.Any(b =>
                            b.BindPoint == tSlot
                            && ((b.Kind == HlslResourceKind.Texture && b.Dimension == HlslSrvDimension.Buffer)
                                || b.Kind == HlslResourceKind.Structured)))
                    {
                        readsVsT0TypedBuffer = true;
                    }
                }
                else if (slot.StartsWith("cs-u", StringComparison.Ordinal)
                         && uint.TryParse(slot[4..], out var uSlot)
                         && (vsT0Rebound.Contains(rhs) || vsT0Captured.Contains(rhs)))
                {
                    if (csRefl.BoundResources.Any(b =>
                            b.BindPoint == uSlot
                            && ((b.Kind == HlslResourceKind.UavRwTyped && b.Dimension == HlslSrvDimension.Buffer)
                                || b.Kind == HlslResourceKind.UavRwStructured)))
                    {
                        writesVsT0TypedUav = true;
                    }
                }
            }

            isBonePaletteRewriteCs = !hasNonBoneGameSource && readsVsT0TypedBuffer && writesVsT0TypedUav;
        }

        var cbCaptured = flowContext?.CbCapturedResources;
        var cbWrittenBack = flowContext?.CbWrittenBackResources;
        var nonCbTainted = flowContext?.NonCbTaintedGameResources;

        // Detect 1D captured-CBV patch Compute Shaders (e.g. material-palette row patching):
        // Pure 1D compute reading explicitly bound `cs-cb*` from captured `ps-cb*`/`vs-cb*` (no unbound game CBs,
        // no non-CB game registers) and writing a buffer UAV (`RWBuffer`/`RWStructuredBuffer`) that is copied/rebound
        // back to `ps-cb*`/`vs-cb*`. Natively supported by Project Bunny DX12 via DX12CaptureBoundSlotBufferSnapshot + ApplyGraphicsCbvSnapshot.
        var isCbvPatchCs = false;
        if (csRefl is not null
            && reflections.All(r => r.Stage == HlslStageKind.Compute)
            && csRefl.ThreadGroupSize is { X: >= 1, Y: 1, Z: 1 }
            && cbCaptured is { Count: > 0 }
            && cbWrittenBack is { Count: > 0 })
        {
            var hasNonCbGameSource = false;
            var readsCapturedCb = false;
            var writesCbvBufferUav = false;
            var allReadCbsBound = true;

            foreach (var (slot, rhs) in preBoundBySlot)
            {
                if (GameGraphicsRegisterSlotRegex.IsMatch(rhs) && !GameGraphicsCBufferSlotRegex.IsMatch(rhs))
                {
                    hasNonCbGameSource = true;
                    break;
                }
                if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                    && nonCbTainted is not null
                    && nonCbTainted.Contains(rhs))
                {
                    hasNonCbGameSource = true;
                    break;
                }

                if (slot.StartsWith("cs-cb", StringComparison.Ordinal)
                    && uint.TryParse(slot[5..], out var cbSlot)
                    && cbCaptured.Contains(rhs)
                    && readCbs.Contains(cbSlot))
                {
                    readsCapturedCb = true;
                }
                else if (slot.StartsWith("cs-u", StringComparison.Ordinal)
                         && uint.TryParse(slot[4..], out var uSlot)
                         && cbWrittenBack.Contains(rhs)
                         && csRefl.BoundResources.Any(b =>
                             b.BindPoint == uSlot
                             && (b.Kind is HlslResourceKind.UavRwStructured or HlslResourceKind.UavRwByteAddress
                                 || (b.Kind == HlslResourceKind.UavRwTyped && b.Dimension == HlslSrvDimension.Buffer))))
                {
                    writesCbvBufferUav = true;
                }
            }

            if (!hasNonCbGameSource)
            {
                foreach (var cb in readCbs.Where(c => c <= 13))
                {
                    if (!preBoundBySlot.TryGetValue($"cs-cb{cb}", out var cbRhs)
                        || !cbRhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        allReadCbsBound = false;
                        break;
                    }
                }
            }

            isCbvPatchCs = !hasNonCbGameSource && allReadCbsBound && readsCapturedCb && writesCbvBufferUav;
        }

        var hasPs = reflections.Any(r => r.Stage == HlslStageKind.Pixel);
        var isPureUiOverlay2D = targetsBackbuffer && hasPs && unboundGameCbs.Count == 0 && capturedGameSource is null;

        if (!isBonePaletteAssembleCs
            && !isMergedSkeletonLbsCs
            && !isBonePaletteRewriteCs
            && !isCbvPatchCs
            && !isPureUiOverlay2D
            && (unboundGameCbs.Count > 0 || capturedGameSource is not null || isCallerTainted))
        {
            var cbReason = unboundGameCbs.Count > 0
                ? $"Reads game native ConstantBuffer slot(s): cb{string.Join(", cb", unboundGameCbs)}"
                : (capturedGameSource is not null
                    ? $"Reads/rewrites captured game pipeline register ({capturedGameSource})"
                    : "Reads/rewrites captured game ConstantBuffer or register via caller CommandList");
            return new ClassifiedCustomShaderInfo(
                section.Name, doc.SourcePath, HlslSemanticCategory.GameCbCoupledEffect,
                cbReason, reflections, readsIniParams, readCbs, readSrvs, writtenUavs, targetsBackbuffer);
        }

        HlslSemanticCategory category = HlslSemanticCategory.SelfContainedAuxiliaryShader;
        string reason = "Self-contained custom shader stage";

        if (isBonePaletteAssembleCs)
        {
            category = HlslSemanticCategory.BonePaletteAssembleCompute;
            reason = "Multi-part vs-t0 bone-palette assembly compute (>= 2 bone sources -> merged bone UAV)";
        }
        else if (isMergedSkeletonLbsCs)
        {
            category = HlslSemanticCategory.MergedSkeletonLbsCompute;
            reason = "Merged-skeleton custom LBS skinning compute (assembled bone UAV + pos/blend -> skinned VB UAV)";
        }
        else if (isBonePaletteRewriteCs)
        {
            category = HlslSemanticCategory.BonePaletteRewriteCompute;
            reason = "DX11 vs-t0 bone-palette rewrite compute (Buffer<float4> -> RWBuffer<float4>)";
        }
        else if (isCbvPatchCs)
        {
            category = HlslSemanticCategory.CbvPatchCompute;
            reason = "1D captured-CBV patch compute (ps-cb/vs-cb -> RWBuffer -> ps-cb/vs-cb)";
        }
        else if (hasPs && targetsModRenderTargets)
        {
            var mrtCount = reflections.First(r => r.Stage == HlslStageKind.Pixel).OutputParameterCount;
            category = HlslSemanticCategory.SelfContainedOffscreenBake;
            reason = $"Offscreen graphics MRT bake ({mrtCount} SV_Target output(s))";
        }
        else if (hasPs && targetsBackbuffer)
        {
            category = HlslSemanticCategory.UiOverlay2D;
            reason = "Self-contained 2D UI overlay rendering to backbuffer";
        }
        else if (csRefl is not null)
        {
            var uavs = csRefl.BoundResources
                .Where(b => b.Kind is HlslResourceKind.UavRwTyped
                    or HlslResourceKind.UavRwStructured
                    or HlslResourceKind.UavRwByteAddress
                    or HlslResourceKind.UavAppendStructured
                    or HlslResourceKind.UavConsumeStructured
                    or HlslResourceKind.UavRwStructuredWithCounter)
                .ToList();

            if (uavs.Any(u => u.Kind == HlslResourceKind.UavRwTyped
                              && u.Dimension is HlslSrvDimension.Texture2D or HlslSrvDimension.Texture2DArray))
            {
                category = HlslSemanticCategory.SelfContainedOffscreenBake;
                reason = "Compute RWTexture2D/Array procedural/HSL texture bake";
            }
            else
            {
                var is1DThreadGroup = csRefl.ThreadGroupSize.X >= 1 && csRefl.ThreadGroupSize.Y == 1 && csRefl.ThreadGroupSize.Z == 1;
                var writesBufferUav = uavs.Any(u =>
                    u.Kind is HlslResourceKind.UavRwStructured or HlslResourceKind.UavRwByteAddress
                    || (u.Kind == HlslResourceKind.UavRwTyped && u.Dimension == HlslSrvDimension.Buffer));

                if (is1DThreadGroup && writesBufferUav)
                {
                    var hasCounterUav = uavs.Any(u => u.Kind is HlslResourceKind.UavAppendStructured
                        or HlslResourceKind.UavConsumeStructured
                        or HlslResourceKind.UavRwStructuredWithCounter);
                    var allUavsAreVertexStride = uavs.All(u =>
                        u.Kind == HlslResourceKind.UavRwStructured && u.NumSamplesOrStride is 12 or 24 or 32 or 40);
                    var writesIbBuffer = flowContext is not null
                        && preBoundBySlot.Any(kv =>
                            kv.Key.StartsWith("cs-u", StringComparison.OrdinalIgnoreCase)
                            && flowContext.IbConsumedResources.Contains(kv.Value));
                    var readsMergedSkeleton = effectiveBoundBySlot.Values
                        .SelectMany(vals => vals)
                        .Any(v => v.Contains(@"MergedSkeleton\", StringComparison.OrdinalIgnoreCase)
                                  || v.Equals("Resource_V4_MergedSkeleton_Store", StringComparison.OrdinalIgnoreCase));

                    if (writesIbBuffer || hasCounterUav || (!readsMergedSkeleton && uavs.Count >= 2 && !allUavsAreVertexStride))
                    {
                        category = HlslSemanticCategory.DynamicIbOrTopologyCompute;
                        reason = writesIbBuffer
                            ? "1D dynamic IndexBuffer generator compute"
                            : $"1D topology/index-stream compute ({uavs.Count} buffer UAV(s))";
                    }
                    else
                    {
                        category = HlslSemanticCategory.VertexMorphCompute;
                        reason = $"1D buffer deform/morph compute (numthreads={csRefl.ThreadGroupSize.X},1,1)";
                    }
                }
            }
        }

        var sm6Checked = false;
        var sm6Ok = false;
        var sm6Signed = false;
        var sm6Norm = false;
        string? sm6Err = null;

        if (verifySm6WithDxc && ClassifiedCustomShaderInfo.IsPortableSelfContainedCategory(category))
        {
            sm6Checked = true;
            sm6Ok = true;
            sm6Signed = true;
            var sm6Errors = new List<string>();

            foreach (var (stage, vfsPath, isBinary) in resolvedStageFiles)
            {
                if (vfsPath is null) continue;
                if (isBinary)
                {
                    var raw = vfs.ReadBytes(vfsPath);
                    if (DxcCompilerInterop.IsDxilContainer(raw, out var binSigned))
                    {
                        sm6Signed &= binSigned;
                    }
                    else
                    {
                        sm6Ok = false;
                        sm6Signed = false;
                        sm6Errors.Add($"{stage}: Precompiled DXBC binary without HLSL source ({vfsPath})");
                    }
                    continue;
                }

                var cacheKey = (vfsPath.ToLowerInvariant(), stage);
                if (sm6Cache is null || !sm6Cache.TryGetValue(cacheKey, out var sm6Res))
                {
                    var shaderBytes = vfs.ReadBytes(vfsPath);
                    var shaderDir = Dx11IniSyntax.GetPosixParent(vfsPath);
                    sm6Res = DxcCompilerInterop.CompileToSm6(
                        shaderBytes,
                        vfsPath,
                        stage,
                        entryPoint: "main",
                        includeResolver: incRel =>
                        {
                            var resolvedInc = vfs.ResolvePath(shaderDir, incRel) ?? vfs.ResolvePath(doc.BaseDirPosix, incRel);
                            return resolvedInc is not null && vfs.HasBytes(resolvedInc) ? vfs.ReadBytes(resolvedInc) : null;
                        });
                    if (sm6Cache is not null)
                    {
                        sm6Cache[cacheKey] = sm6Res;
                    }
                }

                if (!sm6Res.Succeeded)
                {
                    sm6Ok = false;
                    sm6Signed = false;
                    sm6Errors.Add($"{stage}({vfsPath}): {sm6Res.Diagnostics}");
                }
                else
                {
                    sm6Signed &= sm6Res.SignedDxil;
                    sm6Norm |= sm6Res.UsedSourceNormalization;
                }
            }

            if (sm6Errors.Count > 0)
            {
                sm6Err = string.Join(" | ", sm6Errors);
            }
        }

        return new ClassifiedCustomShaderInfo(
            section.Name,
            doc.SourcePath,
            category,
            reason,
            reflections,
            readsIniParams,
            readCbs,
            readSrvs,
            writtenUavs,
            targetsBackbuffer,
            Sm6Checked: sm6Checked,
            Sm6CompileSucceeded: sm6Ok,
            Sm6SignedDxil: sm6Signed,
            Sm6UsedNormalization: sm6Norm,
            Sm6CompileError: sm6Err);
    }

    private static List<IniAssignmentStmt> CollectPreExecutionAssignments(IReadOnlyList<IniStmtNode> stmts)
    {
        var list = new List<IniAssignmentStmt>();
        CollectPreExecutionAssignmentsCore(stmts, list);
        return list;
    }

    private static bool CollectPreExecutionAssignmentsCore(IReadOnlyList<IniStmtNode> stmts, List<IniAssignmentStmt> output)
    {
        foreach (var s in stmts)
        {
            if (s is IniDrawStmt)
            {
                return true; // Hit draw/dispatch boundary; subsequent statements are post-draw restores.
            }
            if (s is IniAssignmentStmt a)
            {
                if (a.Phase != IniStmtPhase.Post)
                {
                    output.Add(a);
                }
            }
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    CollectPreExecutionAssignmentsCore(br.Body, output);
                }
            }
        }
        return false;
    }

    private static List<IniAssignmentStmt> CollectAllAssignments(IReadOnlyList<IniStmtNode> stmts)
    {
        var list = new List<IniAssignmentStmt>();
        foreach (var s in stmts)
        {
            if (s is IniAssignmentStmt a)
            {
                list.Add(a);
            }
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    list.AddRange(CollectAllAssignments(br.Body));
                }
            }
        }
        return list;
    }
}
