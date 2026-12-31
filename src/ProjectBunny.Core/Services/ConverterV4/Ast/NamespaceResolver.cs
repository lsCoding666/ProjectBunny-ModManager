using System.Text.RegularExpressions;

namespace ProjectBunny.Core.Services.ConverterV4.Ast;

public enum IniSymbolKind
{
    GlobalVariable = 0,
    Resource = 1,
    CommandList = 2,
    CustomShader = 3
}

public sealed record IniResolvedSymbol(
    IniSymbolKind Kind,
    string Namespace,
    string LocalName,
    string QualifiedKey,
    string FlattenedUniqueName);

public sealed record NamespaceResolutionResult(
    IReadOnlyList<IniDocumentNode> FlattenedDocuments,
    IReadOnlyDictionary<string, IniResolvedSymbol> SymbolTable,
    IReadOnlySet<string> ExternalNamespaceReferences,
    bool UnwrappedExternalManagerGuards = false,
    bool InjectedSyntheticActive = false);

public static class NamespaceResolver
{
    private static readonly string[] PreservedExternalNamespaces =
    [
        "PB",
        "ZZMI",
        "TTL",
        "RabbitFX",
        "KatMatcapFX",
        "SlotFix",
        "ShaderFixes",
        "TexFx",
        "Healthbar",
        "zHealthbar",
        "Shapekeys",
        "Character",
        "MergedSkeleton",
        "Game"
    ];

    private static readonly string[] ExternalModManagerNamespaces =
    [
        "modmanageragl",
        "dmm",
        "dynamicmodmanager",
        "skinselect"
    ];

    private static readonly Regex QualifiedTokenRegex = new(
        @"(?<prefix>\$\\|Resource\\|CommandList\\|CustomShader\\)(?<path>[\p{L}\p{Nd}_.\-\\]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Full-target qualified token that may include spaces in implicit folder/file-path namespaces
    // (e.g. `run = CommandList\mods\night vine eldreda full ver 4.0\a.ini\RosterSawSmall`).
    private static readonly Regex FullPathQualifiedTargetRegex = new(
        @"^(?<prefix>\$\\|Resource\\|CommandList\\|CustomShader\\)(?<path>.+\\(?<leaf>[\p{L}\p{Nd}_.\-]+))$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UnqualifiedVarRegex = new(
        @"(?<![\\\p{L}\p{Nd}_.])\$(?<name>[\p{L}_][\p{L}\p{Nd}_]*)",
        RegexOptions.Compiled);

    private static readonly Regex UnqualifiedSectionOrResRegex = new(
        @"(?<![\\\p{L}\p{Nd}_.])(?<kind>Resource|CommandList|CustomShader)(?!\\)(?<tail>(?:-(?!>)|[\p{L}\p{Nd}_.])+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static NamespaceResolutionResult ResolveAndFlatten(
        IReadOnlyList<IniDocumentNode> rawDocs,
        bool unwrapExternalManagerGuards = false,
        bool isolateMultiIniCollisions = false)
    {
        var docs = rawDocs;
        var unwrappedGuards = false;
        var injectedActive = false;

        if (unwrapExternalManagerGuards)
        {
            (docs, unwrappedGuards, injectedActive) = UnwrapExternalModManagerGuardsAst(docs);
        }

        // Compute effective namespace per document (explicit `DeclaredNamespace`, or synthetic `ini{i}_{stem}` when
        // 2+ un-namespaced INIs declare colliding `global $var`, `[Key*]`, or `[Resource*]` sections).
        // When an author explicitly sets `namespace = mods\...\a.ini` (file-path self-namespace ending in `.ini`),
        // treat it as root-unprefixed unless another INI also lacks a non-.ini namespace and collides on symbol names,
        // while still indexing its original `DeclaredNamespace` for cross-INI qualified lookups!
        var rawDeclaredNamespaces = new string[docs.Count];
        var effectiveNamespaces = new string[docs.Count];
        for (var i = 0; i < docs.Count; i++)
        {
            var norm = NormalizeNamespace(docs[i].DeclaredNamespace);
            rawDeclaredNamespaces[i] = norm;
            effectiveNamespaces[i] = norm.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : norm;
        }

        if (isolateMultiIniCollisions && docs.Count > 1)
        {
            var varOwners = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            var keyOwners = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            var resOwners = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < docs.Count; i++)
            {
                if (!string.IsNullOrEmpty(effectiveNamespaces[i])) continue;
                foreach (var sec in docs[i].Sections)
                {
                    if (sec.Kind == IniSectionKind.Key)
                    {
                        AddOwner(keyOwners, sec.Name, i);
                    }
                    else if (sec.Kind == IniSectionKind.Resource && !sec.Name.Contains('\\'))
                    {
                        AddOwner(resOwners, sec.Name, i);
                    }
                    else if (sec.Kind == IniSectionKind.Constants)
                    {
                        foreach (var vd in CollectVarDecls(sec.Statements))
                        {
                            if (vd.IsLocal || (!vd.IsGlobal && !vd.IsPersist) || vd.VariableName.StartsWith("$\\", StringComparison.Ordinal)) continue;
                            if (vd.VariableName.Equals("$active", StringComparison.OrdinalIgnoreCase)
                                || vd.VariableName.Equals("$creditinfo", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            AddOwner(varOwners, vd.VariableName, i);
                        }
                    }
                }
            }

            var collidingIndices = varOwners.Values
                .Concat(keyOwners.Values)
                .Concat(resOwners.Values)
                .Where(list => list.Count > 1)
                .SelectMany(list => list)
                .Distinct()
                .ToList();

            foreach (var idx in collidingIndices)
            {
                var stem = SanitizeNamespaceSlug(Path.GetFileNameWithoutExtension(docs[idx].SourcePath));
                effectiveNamespaces[idx] = $"ini{idx}_{stem}";
            }
        }

        var hasCrossFilePathRefs = docs.Any(DocContainsCrossNamespacePathToken);
        if (effectiveNamespaces.All(string.IsNullOrEmpty) && !hasCrossFilePathRefs)
        {
            return new NamespaceResolutionResult(
                FlattenedDocuments: docs,
                SymbolTable: new Dictionary<string, IniResolvedSymbol>(StringComparer.OrdinalIgnoreCase),
                ExternalNamespaceReferences: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                UnwrappedExternalManagerGuards: unwrappedGuards,
                InjectedSyntheticActive: injectedActive);
        }

        var symbolByQualified = new Dictionary<string, IniResolvedSymbol>(StringComparer.OrdinalIgnoreCase);
        var localSymbolsByDoc = new Dictionary<int, Dictionary<string, IniResolvedSymbol>>();
        var symbolsByNamespace = new Dictionary<string, Dictionary<string, IniResolvedSymbol>>(StringComparer.OrdinalIgnoreCase);
        var docIndicesByIniFileName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var usedFlatNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < docs.Count; i++)
        {
            var fn = Path.GetFileName(docs[i].SourcePath);
            if (!string.IsNullOrEmpty(fn))
            {
                if (!docIndicesByIniFileName.TryGetValue(fn, out var list))
                {
                    list = [];
                    docIndicesByIniFileName[fn] = list;
                }
                list.Add(i);
            }
        }

        void RegisterSymbol(int docIdx, string ns, IniSymbolKind kind, string rawName)
        {
            var localName = StripKindPrefix(kind, rawName);
            var qualKey = BuildQualifiedKey(kind, ns, localName);
            if (!symbolByQualified.TryGetValue(qualKey, out var sym))
            {
                string flatName;
                if (string.IsNullOrEmpty(ns))
                {
                    flatName = BuildRawPrefixedName(kind, localName);
                }
                else
                {
                    var safeNs = SanitizeNamespaceSlug(ns);
                    flatName = kind switch
                    {
                        IniSymbolKind.GlobalVariable => $"$ns_{safeNs}_{localName}",
                        IniSymbolKind.Resource => $"Resource_ns_{safeNs}_{localName}",
                        IniSymbolKind.CommandList => $"CommandList_ns_{safeNs}_{localName}",
                        IniSymbolKind.CustomShader => $"CustomShader_ns_{safeNs}_{localName}",
                        _ => rawName
                    };
                }

                var baseFlat = flatName;
                var suffix = 2;
                while (!usedFlatNames.Add(flatName))
                {
                    flatName = $"{baseFlat}_{suffix++}";
                }

                sym = new IniResolvedSymbol(kind, ns, localName, qualKey, flatName);
                symbolByQualified[qualKey] = sym;
            }

            var rawPrefixed = BuildRawPrefixedName(kind, localName);
            if (!localSymbolsByDoc.TryGetValue(docIdx, out var docMap))
            {
                docMap = new Dictionary<string, IniResolvedSymbol>(StringComparer.OrdinalIgnoreCase);
                localSymbolsByDoc[docIdx] = docMap;
            }
            docMap[rawPrefixed] = sym;

            if (!string.IsNullOrEmpty(ns))
            {
                if (!symbolsByNamespace.TryGetValue(ns, out var nsMap))
                {
                    nsMap = new Dictionary<string, IniResolvedSymbol>(StringComparer.OrdinalIgnoreCase);
                    symbolsByNamespace[ns] = nsMap;
                }
                nsMap[rawPrefixed] = sym;
            }

            var rawDeclNs = rawDeclaredNamespaces[docIdx];
            if (!string.IsNullOrEmpty(rawDeclNs) && !rawDeclNs.Equals(ns, StringComparison.OrdinalIgnoreCase))
            {
                symbolByQualified.TryAdd(BuildQualifiedKey(kind, rawDeclNs, localName), sym);
            }
        }

        for (var dIdx = 0; dIdx < docs.Count; dIdx++)
        {
            var doc = docs[dIdx];
            var ns = effectiveNamespaces[dIdx];
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.Constants)
                {
                    foreach (var vd in CollectVarDecls(sec.Statements))
                    {
                        if (!vd.IsLocal && (vd.IsGlobal || vd.IsPersist) && !vd.VariableName.StartsWith("$\\", StringComparison.Ordinal))
                        {
                            RegisterSymbol(dIdx, ns, IniSymbolKind.GlobalVariable, vd.VariableName);
                        }
                    }
                }
                else if (sec.Kind == IniSectionKind.Resource && !sec.Name.Contains('\\'))
                {
                    RegisterSymbol(dIdx, ns, IniSymbolKind.Resource, sec.Name);
                }
                else if (sec.Kind == IniSectionKind.CommandList && !sec.Name.Contains('\\'))
                {
                    RegisterSymbol(dIdx, ns, IniSymbolKind.CommandList, sec.Name);
                }
                else if (sec.Kind == IniSectionKind.CustomShader && !sec.Name.Contains('\\'))
                {
                    RegisterSymbol(dIdx, ns, IniSymbolKind.CustomShader, sec.Name);
                }
            }
        }

        var externalRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        IniResolvedSymbol? TryResolveQualifiedSymbol(IniSymbolKind kind, string targetNs, string local)
        {
            var qKey = BuildQualifiedKey(kind, targetNs, local);
            if (symbolByQualified.TryGetValue(qKey, out var direct))
            {
                return direct;
            }

            // Implicit 3DMigoto file-path namespace resolution:
            // e.g. `mods\night vine eldreda full ver 4.0\a.ini` -> matches `a.ini` in package!
            var lastNsSeg = targetNs.Contains('\\')
                ? targetNs[(targetNs.LastIndexOf('\\') + 1)..]
                : targetNs;
            if (lastNsSeg.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)
                && docIndicesByIniFileName.TryGetValue(lastNsSeg, out var candDocIndices))
            {
                var rawLookup = BuildRawPrefixedName(kind, local);
                foreach (var candIdx in candDocIndices)
                {
                    if (localSymbolsByDoc.TryGetValue(candIdx, out var candMap)
                        && candMap.TryGetValue(rawLookup, out var hit))
                    {
                        return hit;
                    }
                }
            }

            return null;
        }

        string RewriteSingleFullTarget(string target, int docIdx, HashSet<string>? sectionLocals = null)
        {
            if (string.IsNullOrWhiteSpace(target)) return target;
            var trimmed = target.Trim();

            // Exact unqualified lookup first so CommandList/CustomShader/Resource names containing spaces
            // (e.g. `run = CommandList_IB_Yi Xuan_C1_身体_Component1`) resolve cleanly before token-regex splitting.
            if (!trimmed.Contains('\\'))
            {
                if (localSymbolsByDoc.TryGetValue(docIdx, out var curMap)
                    && curMap.TryGetValue(trimmed, out var exactLocal))
                {
                    return exactLocal.FlattenedUniqueName;
                }
                var curNs = effectiveNamespaces[docIdx];
                if (!string.IsNullOrEmpty(curNs)
                    && symbolsByNamespace.TryGetValue(curNs, out var nsMap)
                    && nsMap.TryGetValue(trimmed, out var exactNs))
                {
                    return exactNs.FlattenedUniqueName;
                }
            }

            var m = FullPathQualifiedTargetRegex.Match(trimmed);
            if (!m.Success)
            {
                return RewriteExprOrToken(target, docIdx, sectionLocals);
            }

            var prefix = m.Groups["prefix"].Value;
            var path = m.Groups["path"].Value;
            var lastSlash = path.LastIndexOf('\\');
            if (lastSlash <= 0 || lastSlash >= path.Length - 1)
            {
                return RewriteExprOrToken(target, docIdx, sectionLocals);
            }

            var targetNs = NormalizeNamespace(path[..lastSlash]);
            var local = path[(lastSlash + 1)..];
            if (IsPreservedExternalNamespace(targetNs))
            {
                externalRefs.Add(targetNs);
                return target;
            }

            var kind = ParsePrefixKind(prefix);
            var resolved = TryResolveQualifiedSymbol(kind, targetNs, local);
            return resolved is not null ? resolved.FlattenedUniqueName : RewriteExprOrToken(target, docIdx, sectionLocals);
        }

        string RewriteExprOrToken(string text, int docIdx, HashSet<string>? sectionLocals = null)
        {
            if (string.IsNullOrEmpty(text)) return text;

            var step1 = QualifiedTokenRegex.Replace(text, m =>
            {
                var prefix = m.Groups["prefix"].Value;
                var path = m.Groups["path"].Value;
                var lastSlash = path.LastIndexOf('\\');
                if (lastSlash <= 0 || lastSlash >= path.Length - 1)
                {
                    return m.Value;
                }

                var targetNs = NormalizeNamespace(path[..lastSlash]);
                var local = path[(lastSlash + 1)..];
                if (IsPreservedExternalNamespace(targetNs))
                {
                    externalRefs.Add(targetNs);
                    return m.Value;
                }

                var kind = ParsePrefixKind(prefix);
                var resolved = TryResolveQualifiedSymbol(kind, targetNs, local);
                return resolved is not null ? resolved.FlattenedUniqueName : m.Value;
            });

            var currentNs = effectiveNamespaces[docIdx];
            if (string.IsNullOrEmpty(currentNs))
            {
                return step1;
            }

            localSymbolsByDoc.TryGetValue(docIdx, out var curMap);
            symbolsByNamespace.TryGetValue(currentNs, out var nsMap);
            if (curMap is null && nsMap is null)
            {
                return step1;
            }

            IniResolvedSymbol? LookupUnqualifiedSymbol(string rawToken)
            {
                if (curMap is not null && curMap.TryGetValue(rawToken, out var sym))
                {
                    return sym;
                }
                if (nsMap is not null && nsMap.TryGetValue(rawToken, out sym))
                {
                    return sym;
                }
                return null;
            }

            var step2 = UnqualifiedVarRegex.Replace(step1, m =>
                sectionLocals?.Contains(m.Value) == true
                    ? m.Value
                    : (LookupUnqualifiedSymbol(m.Value) is { } sym ? sym.FlattenedUniqueName : m.Value));

            var step3 = UnqualifiedSectionOrResRegex.Replace(step2, m =>
                LookupUnqualifiedSymbol(m.Value) is { } sym ? sym.FlattenedUniqueName : m.Value);

            return step3;
        }

        IniStmtNode RewriteStmt(IniStmtNode stmt, int docIdx, bool isResourceSection, HashSet<string>? sectionLocals)
        {
            switch (stmt)
            {
                case IniVarDeclStmt vd:
                {
                    var newVar = vd.IsLocal ? vd.VariableName : RewriteExprOrToken(vd.VariableName, docIdx, sectionLocals);
                    var newInit = vd.InitialValueExpr is null ? null : RewriteExprOrToken(vd.InitialValueExpr, docIdx, sectionLocals);
                    return vd with { VariableName = newVar, InitialValueExpr = newInit };
                }
                case IniAssignmentStmt a:
                {
                    var lhsKey = a.LeftTarget;
                    var isFilePathRhs = lhsKey.Equals("filename", StringComparison.OrdinalIgnoreCase)
                        || (!isResourceSection && lhsKey.ToLowerInvariant() is "vs" or "ps" or "cs" or "gs" or "hs" or "ds" or "include" or "include_recursive");

                    var newLhs = RewriteExprOrToken(lhsKey, docIdx, sectionLocals);
                    var newRhs = isFilePathRhs ? a.RightRawValue : RewriteExprOrToken(a.RightRawValue, docIdx, sectionLocals);
                    var newClean = isFilePathRhs || a.CleanTargetExpr is null ? a.CleanTargetExpr : RewriteSingleFullTarget(a.CleanTargetExpr, docIdx, sectionLocals);
                    return a with { LeftTarget = newLhs, RightRawValue = newRhs, CleanTargetExpr = newClean };
                }
                case IniRunStmt r:
                    return r with { TargetSection = RewriteSingleFullTarget(r.TargetSection, docIdx, sectionLocals) };
                case IniDrawStmt d:
                    return d with { ArgumentsRaw = RewriteExprOrToken(d.ArgumentsRaw, docIdx, sectionLocals) };
                case IniClearStmt c:
                    return c with { ArgumentsRaw = RewriteExprOrToken(c.ArgumentsRaw, docIdx, sectionLocals) };
                case IniIfChainStmt ic:
                {
                    var newBranches = new List<IniIfBranch>(ic.Branches.Count);
                    foreach (var br in ic.Branches)
                    {
                        var newCondRaw = br.ConditionRaw is null ? null : RewriteExprOrToken(br.ConditionRaw, docIdx, sectionLocals);
                        var newCondAst = newCondRaw is null ? null : IniExprParser.TryParse(newCondRaw, out _);
                        var newBody = br.Body.Select(s => RewriteStmt(s, docIdx, isResourceSection, sectionLocals)).ToList();
                        newBranches.Add(new IniIfBranch(br.LineNumber, newCondRaw, newCondAst, newBody));
                    }
                    return ic with { Branches = newBranches };
                }
                default:
                    return stmt;
            }
        }

        var flattenedDocs = new List<IniDocumentNode>(docs.Count);
        for (var dIdx = 0; dIdx < docs.Count; dIdx++)
        {
            var doc = docs[dIdx];
            var ns = effectiveNamespaces[dIdx];
            localSymbolsByDoc.TryGetValue(dIdx, out var curMap);
            symbolsByNamespace.TryGetValue(ns, out var nsMap);
            var safeNs = string.IsNullOrEmpty(ns) ? string.Empty : SanitizeNamespaceSlug(ns);

            var newHeaders = doc.HeaderStatements
                .Where(h => !(h is IniAssignmentStmt a && a.LeftTarget.Equals("namespace", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            var newSections = new List<IniSectionNode>(doc.Sections.Count);
            foreach (var sec in doc.Sections)
            {
                var newSecName = sec.Name;
                if (!string.IsNullOrEmpty(ns))
                {
                    if ((curMap is not null && curMap.TryGetValue(sec.Name, out var secSym))
                        || (nsMap is not null && nsMap.TryGetValue(sec.Name, out secSym)))
                    {
                        newSecName = secSym.FlattenedUniqueName;
                    }
                    else if (sec.Kind == IniSectionKind.Key && !sec.Name.Contains('\\'))
                    {
                        var baseKeyFlat = $"Key_ns_{safeNs}_{sec.Name[3..]}";
                        var keyFlat = baseKeyFlat;
                        var kSuffix = 2;
                        while (!usedFlatNames.Add(keyFlat))
                        {
                            keyFlat = $"{baseKeyFlat}_{kSuffix++}";
                        }
                        newSecName = keyFlat;
                    }
                }

                var isRes = sec.Kind == IniSectionKind.Resource;
                HashSet<string>? sectionLocals = null;
                if (sec.RawPayloadBody is null && sec.Kind != IniSectionKind.Constants)
                {
                    foreach (var vd in CollectVarDecls(sec.Statements))
                    {
                        if (vd.IsLocal)
                        {
                            sectionLocals ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            sectionLocals.Add(vd.VariableName);
                        }
                    }
                }

                var newStmts = sec.RawPayloadBody is not null
                    ? sec.Statements
                    : sec.Statements.Select(s => RewriteStmt(s, dIdx, isRes, sectionLocals)).ToList();

                newSections.Add(sec with { Name = newSecName, Statements = newStmts });
            }

            flattenedDocs.Add(doc with
            {
                DeclaredNamespace = null,
                HeaderStatements = newHeaders,
                Sections = newSections
            });
        }

        return new NamespaceResolutionResult(
            flattenedDocs,
            symbolByQualified,
            externalRefs,
            UnwrappedExternalManagerGuards: unwrappedGuards,
            InjectedSyntheticActive: injectedActive);
    }

    private static (IReadOnlyList<IniDocumentNode> Docs, bool Modified, bool InjectedActive) UnwrapExternalModManagerGuardsAst(
        IReadOnlyList<IniDocumentNode> docs)
    {
        var declaredNamespaces = new HashSet<string>(
            docs.Where(d => !string.IsNullOrWhiteSpace(d.DeclaredNamespace))
                .Select(d => NormalizeNamespace(d.DeclaredNamespace)),
            StringComparer.OrdinalIgnoreCase);

        bool IsExternalSlotClause(string clause)
        {
            var c = clause.Trim();
            while (c.StartsWith('(') && c.EndsWith(')') && c.Length >= 2)
            {
                c = c[1..^1].Trim();
            }

            foreach (var mgr in ExternalModManagerNamespaces)
            {
                if (c.Contains($"$\\{mgr}\\", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            var slotM = Regex.Match(
                c,
                @"^(?:\$managed_slot_id\s*[!=]==?\s*\$\\([A-Za-z0-9_.\-\\]+)\\[A-Za-z_][A-Za-z0-9_]*|\$\\([A-Za-z0-9_.\-\\]+)\\[A-Za-z_][A-Za-z0-9_]*\s*[!=]==?\s*\$managed_slot_id)$",
                RegexOptions.IgnoreCase);
            if (slotM.Success)
            {
                var ns = NormalizeNamespace(slotM.Groups[1].Success ? slotM.Groups[1].Value : slotM.Groups[2].Value);
                return !declaredNamespaces.Contains(ns);
            }

            return false;
        }

        var hasExistingActive = docs.Any(d => d.Sections
            .Where(s => s.Kind == IniSectionKind.Constants)
            .SelectMany(s => CollectVarDecls(s.Statements))
            .Any(v => v.IsGlobal && v.VariableName.Equals("$active", StringComparison.OrdinalIgnoreCase)));

        var modifiedAny = false;
        var needsActiveCondition = false;
        var firstModifiedDocIdx = -1;

        List<IniStmtNode> UnwrapStatements(IReadOnlyList<IniStmtNode> stmts, IniSectionKind secKind, ref bool docMod)
        {
            var list = new List<IniStmtNode>(stmts.Count);
            foreach (var s in stmts)
            {
                if (secKind == IniSectionKind.Constants
                    && s is IniVarDeclStmt vd
                    && vd.VariableName.Equals("$managed_slot_id", StringComparison.OrdinalIgnoreCase))
                {
                    docMod = true;
                    continue;
                }

                if (secKind == IniSectionKind.Key
                    && s is IniAssignmentStmt ka
                    && ka.LeftTarget.Equals("condition", StringComparison.OrdinalIgnoreCase)
                    && !ka.RightRawValue.Contains("||", StringComparison.Ordinal))
                {
                    var parts = ka.RightRawValue.Split("&&").Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
                    var kept = parts.Where(p => !IsExternalSlotClause(p)).ToList();
                    if (kept.Count != parts.Count)
                    {
                        docMod = true;
                        var newRhs = kept.Count > 0 ? string.Join(" && ", kept) : "$active == 1";
                        if (kept.Count == 0) needsActiveCondition = true;
                        list.Add(ka with { RightRawValue = newRhs, CleanTargetExpr = newRhs });
                        continue;
                    }
                }

                if (s is IniIfChainStmt ic)
                {
                    if (ic.Branches.Count == 1 && ic.Branches[0].ConditionRaw is { } condRaw
                        && !condRaw.Contains("||", StringComparison.Ordinal))
                    {
                        var parts = condRaw.Split("&&").Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
                        var kept = parts.Where(p => !IsExternalSlotClause(p)).ToList();
                        if (kept.Count == 0 && parts.Count > 0)
                        {
                            docMod = true;
                            list.AddRange(UnwrapStatements(ic.Branches[0].Body, secKind, ref docMod));
                            continue;
                        }
                        if (kept.Count < parts.Count)
                        {
                            docMod = true;
                            var newCond = string.Join(" && ", kept);
                            var inner = UnwrapStatements(ic.Branches[0].Body, secKind, ref docMod);
                            list.Add(ic with
                            {
                                Branches = [new IniIfBranch(ic.Branches[0].LineNumber, newCond, IniExprParser.TryParse(newCond, out _), inner)]
                            });
                            continue;
                        }
                    }

                    var rebuiltBranches = new List<IniIfBranch>(ic.Branches.Count);
                    foreach (var br in ic.Branches)
                    {
                        rebuiltBranches.Add(br with { Body = UnwrapStatements(br.Body, secKind, ref docMod) });
                    }
                    list.Add(ic with { Branches = rebuiltBranches });
                    continue;
                }

                list.Add(s);
            }
            return list;
        }

        var outDocs = new List<IniDocumentNode>(docs.Count);
        for (var dIdx = 0; dIdx < docs.Count; dIdx++)
        {
            var doc = docs[dIdx];
            var docMod = false;
            var newSecs = new List<IniSectionNode>(doc.Sections.Count);
            foreach (var sec in doc.Sections)
            {
                if (sec.RawPayloadBody is not null)
                {
                    newSecs.Add(sec);
                    continue;
                }
                var body = UnwrapStatements(sec.Statements, sec.Kind, ref docMod);
                newSecs.Add(sec with { Statements = body });
            }

            if (docMod)
            {
                modifiedAny = true;
                if (firstModifiedDocIdx < 0) firstModifiedDocIdx = dIdx;
            }
            outDocs.Add(doc with { Sections = newSecs });
        }

        var injected = false;
        if (modifiedAny && needsActiveCondition && !hasExistingActive && firstModifiedDocIdx >= 0)
        {
            var target = outDocs[firstModifiedDocIdx];
            var extraSecs = target.Sections.ToList();
            extraSecs.Add(new IniSectionNode("Constants", IniSectionKind.Constants, 0, 0,
                [new IniVarDeclStmt(0, IsGlobal: true, IsPersist: false, IsLocal: false, "$active", "0")]));
            extraSecs.Add(new IniSectionNode("Present", IniSectionKind.Present, 0, 0,
                [new IniAssignmentStmt(0, IniStmtPhase.Post, "$active", "0", CleanTargetExpr: "0")]));
            outDocs[firstModifiedDocIdx] = target with { Sections = extraSecs };
            injected = true;
        }
        else if (modifiedAny)
        {
            injected = hasExistingActive;
        }

        return (outDocs, modifiedAny, injected);
    }

    private static bool DocContainsCrossNamespacePathToken(IniDocumentNode doc)
    {
        foreach (var sec in doc.Sections)
        {
            if (StatementsContainCrossNamespacePathToken(sec.Statements))
            {
                return true;
            }
        }
        return false;
    }

    private static bool StatementsContainCrossNamespacePathToken(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case IniRunStmt r when r.TargetSection.Contains(".ini\\", StringComparison.OrdinalIgnoreCase):
                    return true;
                case IniAssignmentStmt a when a.RightRawValue.Contains(".ini\\", StringComparison.OrdinalIgnoreCase):
                    return true;
                case IniIfChainStmt ic:
                    if (ic.Branches.Any(b =>
                            (b.ConditionRaw?.Contains(".ini\\", StringComparison.OrdinalIgnoreCase) == true)
                            || StatementsContainCrossNamespacePathToken(b.Body)))
                    {
                        return true;
                    }
                    break;
            }
        }
        return false;
    }

    private static void AddOwner(Dictionary<string, List<int>> map, string key, int idx)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }
        if (!list.Contains(idx)) list.Add(idx);
    }

    private static IniSymbolKind ParsePrefixKind(string prefix) => prefix[0] switch
    {
        '$' => IniSymbolKind.GlobalVariable,
        'R' or 'r' => IniSymbolKind.Resource,
        'C' or 'c' when prefix.StartsWith("Command", StringComparison.OrdinalIgnoreCase) => IniSymbolKind.CommandList,
        _ => IniSymbolKind.CustomShader
    };

    private static IEnumerable<IniVarDeclStmt> CollectVarDecls(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is IniVarDeclStmt vd) yield return vd;
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    foreach (var child in CollectVarDecls(br.Body)) yield return child;
                }
            }
        }
    }

    private static bool IsPreservedExternalNamespace(string ns) =>
        PreservedExternalNamespaces.Any(ext =>
            ns.Equals(ext, StringComparison.OrdinalIgnoreCase)
            || ns.StartsWith(ext + "\\", StringComparison.OrdinalIgnoreCase));

    private static string NormalizeNamespace(string? ns) =>
        string.IsNullOrWhiteSpace(ns) ? string.Empty : ns.Trim().Replace('/', '\\').Trim('\\');

    private static string SanitizeNamespaceSlug(string ns) =>
        Regex.Replace(ns, @"[^A-Za-z0-9]+", "_").Trim('_');

    private static string StripKindPrefix(IniSymbolKind kind, string rawName) => kind switch
    {
        IniSymbolKind.GlobalVariable => rawName.TrimStart('$'),
        IniSymbolKind.Resource when rawName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) => rawName["Resource".Length..],
        IniSymbolKind.CommandList when rawName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase) => rawName["CommandList".Length..],
        IniSymbolKind.CustomShader when rawName.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase) => rawName["CustomShader".Length..],
        _ => rawName
    };

    private static string BuildRawPrefixedName(IniSymbolKind kind, string localName) => kind switch
    {
        IniSymbolKind.GlobalVariable => "$" + localName,
        IniSymbolKind.Resource => "Resource" + localName,
        IniSymbolKind.CommandList => "CommandList" + localName,
        IniSymbolKind.CustomShader => "CustomShader" + localName,
        _ => localName
    };

    private static string BuildQualifiedKey(IniSymbolKind kind, string ns, string localName) =>
        string.IsNullOrEmpty(ns) ? $"{kind}::{localName}" : $"{kind}:{ns}:{localName}";
}
