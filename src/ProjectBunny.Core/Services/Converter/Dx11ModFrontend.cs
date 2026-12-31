using System.Text;
using System.Text.RegularExpressions;

namespace ProjectBunny.Core.Services.Converter;

internal static class Dx11ModFrontend
{
    public static Dx11FrontendIr Parse(
        ModSourceVfs vfs,
        bool namespacesAlreadyFlattened = false,
        IEnumerable<string>? extraActiveFlags = null,
        IEnumerable<string>? extraValidCallableSections = null)
    {
        var iniPaths = vfs.ListActiveIniPaths();
        var blockers = new List<string>();
        var warnings = new List<string>();

        if (iniPaths.Count == 0)
        {
            blockers.Add("压缩包或目录中未找到有效的 .ini 配置文件。");
            return new Dx11FrontendIr(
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
        }

        var docs = new List<ParsedIniDoc>();
        var anyDx12 = false;
        var hasCustomHlsl = false;
        var hlslNames = new List<string>();
        var uiOverlayShaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var gsShaderVfsPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
        var resourcesByKey = new Dictionary<(string Ini, string Name), Dictionary<string, string>>();
        var allActiveFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var rawIniList = new List<(string IniPath, string BaseDir, string Text)>(iniPaths.Count);
        foreach (var iniPath in iniPaths)
        {
            var rawBytes = vfs.ReadBytes(iniPath);
            // Normalize CRLF/CR to LF upfront so all downstream multiline regexes (`$`) work identically on Windows/Unix INIs.
            var text = D3dxIniParser.DecodeUtf8(rawBytes).Replace("\r\n", "\n").Replace('\r', '\n');
            if (D3dxIniParser.HasDx12Marker(text))
            {
                anyDx12 = true;
            }
            rawIniList.Add((iniPath, Dx11IniSyntax.GetPosixParent(iniPath), text));
        }

        if (!anyDx12 && !namespacesAlreadyFlattened)
        {
            rawIniList = UnwrapExternalModManagerGuards(rawIniList, out var injectedActive);
            if (injectedActive)
            {
                allActiveFlags.Add("$active");
                warnings.Add("已自动剥离第三方 DX11 管理器槽位包装条件（如 modmanageragl / managed_slot_id），恢复独立运行与在场热键响应。");
            }
            rawIniList = FlattenModNamespaces(rawIniList);
        }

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

        foreach (var (iniPath, baseDir, text) in rawIniList)
        {
            var sections = Dx11IniSyntax.ParseSections(text);
            docs.Add(new ParsedIniDoc(iniPath, baseDir, text, sections));

            foreach (var (name, body) in sections)
            {
                var kv = Dx11IniSyntax.ParseAssignments(body);
                if (name.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase))
                {
                    callableSectionBodies[name] = body;
                }
                else if (name.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    resourcesByKey[(iniPath, name.ToLowerInvariant())] = kv;
                }
                else if (name.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
                {
                    callableSectionBodies[name] = body;
                    if (Dx11IniSyntax.HlslShaderBindRegex.IsMatch(body))
                    {
                        var gsMatch = Regex.Match(body, @"^[ \t]*gs[ \t]*=[ \t]*(?!null\b)([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                        if (gsMatch.Success)
                        {
                            gsStrippedShaders.Add(name);
                            var gsVfs = vfs.ResolvePath(baseDir, gsMatch.Groups[1].Value.Trim());
                            if (gsVfs is not null) gsShaderVfsPaths.Add(gsVfs);
                        }
                        else if (HlslDx12Shim.Is2dUiOverlayShader(name, body))
                        {
                            uiOverlayShaders[name] = body;
                        }
                        else if (HlslDx12Shim.TryClassifyShapeKeyShader(vfs, baseDir, name, body, out var isAnim))
                        {
                            shapeShaderSections[name] = (iniPath, baseDir, name, body, isAnim);
                        }
                        else if (HlslDx12Shim.TryClassifyCustomLbsSkinningShader(vfs, baseDir, name, body))
                        {
                            customLbsSkinShaders.Add(name);
                        }
                        else
                        {
                            customComputeShaders[name] = (iniPath, baseDir, name, body);
                        }
                    }
                }
            }

            var pendingSkinTexIbHashes = new List<string>();
            var pendingSkinTexGroupConsumed = false;

            foreach (var (name, body) in sections)
            {
                if (!name.StartsWith("TextureOverride", StringComparison.OrdinalIgnoreCase))
                {
                    if (pendingSkinTexGroupConsumed)
                    {
                        pendingSkinTexIbHashes.Clear();
                        pendingSkinTexGroupConsumed = false;
                    }
                    continue;
                }

                var kv = Dx11IniSyntax.ParseAssignments(body);
                if (!kv.TryGetValue("hash", out var rawHash)) continue;
                var hash = rawHash.Trim().ToLowerInvariant();

                // Collect active flags set in VB/IB override blocks.
                var localActives = Dx11IniSyntax.ActiveSetRegex.Matches(body).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                foreach (var a in localActives) allActiveFlags.Add(a);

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
                    if (!Dx11IniSyntax.HasTopLevelAssignment(body, "ib") || Dx11IniSyntax.ContainsTextureBinding(body))
                    {
                        isNullIb = false;
                        isConditionalNullIb = true;
                    }
                }

                var hasVb02 = !string.IsNullOrEmpty(vb0) || !string.IsNullOrEmpty(vb2);
                var hasOnlyVb1 = !hasVb02 && !string.IsNullOrEmpty(vb1) && string.IsNullOrEmpty(ibRes) && !isNullIb;
                var effectiveVbBody = body;

                // Resolve indirect VB overrides that delegate `vb0`/`vb1`/`vb2` into a local `CommandList_*`
                // (e.g. `[TextureOverride_VB_7f32eeae_Position] run = CommandList_VB_7f32eeae_Position`, or split top-level `vb2` + `CommandList` `vb0`).
                if ((string.IsNullOrEmpty(vb0) || string.IsNullOrEmpty(vb2)) && !hasOnlyVb1 && string.IsNullOrEmpty(ibRes) && !isNullIb)
                {
                    foreach (Match rm in Regex.Matches(body, @"^[ \t]*run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    {
                        var target = rm.Groups[1].Value.Trim();
                        if (!target.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!callableSectionBodies.TryGetValue(target, out var cmdBody)) continue;
                        var cmdKv = Dx11IniSyntax.ParseAssignments(cmdBody);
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
                            effectiveVbBody = body + "\n" + cmdBody;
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
                    var stem = Dx11IniSyntax.ExtractMeshStem(name);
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
                    var variants = ExtractVbVariants(effectiveVbBody);
                    var vbFlags = ExtractTopLevelFlagAssignments(effectiveVbBody);
                    var vbExtraTextures = ExtractTopLevelPsTextureBindings(effectiveVbBody);
                    var so0Aliases = ExtractSo0AliasResources(effectiveVbBody);
                    vbGroups.Add(new VbGroupInfo(iniPath, name, effectiveVbBody, hash, vb0, vb2, vb1, null, vbFlags, variants, null, vbExtraTextures, so0Aliases));
                    if (!isCombinedPreSkinAndIbDraw)
                    {
                        continue;
                    }
                }

                if (customLbsSkinShaders.Count > 0 && string.IsNullOrEmpty(ibRes) && !isNullIb)
                {
                    string? lbsCmdName = null;
                    string? lbsBody = null;
                    foreach (Match rm in Regex.Matches(body, @"^[ \t]*run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    {
                        var target = rm.Groups[1].Value.Trim();
                        if (customLbsSkinShaders.Contains(target))
                        {
                            lbsBody = body;
                            break;
                        }
                        if (callableSectionBodies.TryGetValue(target, out var candidateBody)
                            && Regex.Matches(candidateBody, @"^[ \t]*run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                                .Any(cm => customLbsSkinShaders.Contains(cm.Groups[1].Value.Trim())))
                        {
                            lbsCmdName = target;
                            lbsBody = candidateBody;
                            break;
                        }
                    }

                    if (lbsBody is not null)
                    {
                        var lbsVariants = ExtractVbVariants(
                            lbsBody,
                            posSlotRegex: @"^cs-t1\s*=\s*(?:(?:copy|ref)\s+)?([^\s;]+)",
                            blendSlotRegex: @"^cs-t2\s*=\s*(?:(?:copy|ref)\s+)?([^\s;]+)");
                        if (lbsVariants.Count > 0)
                        {
                            if (lbsCmdName is not null) customLbsStrippedCommandLists.Add(lbsCmdName);
                            var vbFlags = ExtractTopLevelFlagAssignments(body);
                            var vbExtraTextures = ExtractTopLevelPsTextureBindings(body);
                            vbGroups.Add(new VbGroupInfo(
                                iniPath,
                                name,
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
                                []));
                            continue;
                        }
                    }
                }

                if (name.Contains("VertexLimitRaise", StringComparison.OrdinalIgnoreCase))
                {
                    var vlrStem = Dx11IniSyntax.ExtractMeshStem(name);
                    if (!string.IsNullOrEmpty(vlrStem))
                    {
                        vlrByStem[(iniPath, vlrStem.ToLowerInvariant())] = hash;
                    }
                    continue;
                }

                var lodMatch = Dx11IniSyntax.LodNamedRangeRegex.Match(name);
                int? count = kv.TryGetValue("match_index_count", out var cStr) && int.TryParse(cStr, out var cVal)
                    ? cVal
                    : (lodMatch.Success ? int.Parse(lodMatch.Groups[1].Value) : null);
                int fVal = 0;
                var hasFirst = kv.TryGetValue("match_first_index", out var fStr) && int.TryParse(fStr, out fVal);
                var first = hasFirst ? fVal : (lodMatch.Success ? int.Parse(lodMatch.Groups[2].Value) : 0);

                // Inline local `run = CommandList*` in merged.ini-style IB draw / IB wrapper / texture override sections
                // (e.g. `[TextureOverrideZhuYuanBodyA] run = CommandListZhuYuanBodyA` switching `ib = ...` across `$swapvar`).
                var effectiveBody = isConditionalNullIb
                    ? Regex.Replace(body, @"^([ \t]*)ib[ \t]*=[ \t]*null\b", "$1handling = skip", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                    : body;
                if (string.IsNullOrEmpty(ibRes) && !isNullIb)
                {
                    var expanded = Regex.Replace(
                        effectiveBody,
                        @"^[ \t]*run[ \t]*=[ \t]*([^\s;]+)[ \t]*(?:;.*)?\r?$",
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
                            if (cmdHasIb || cmdHasTex || cmdHasWrapperSkip)
                            {
                                return cmdBody;
                            }
                            return rm.Value;
                        },
                        RegexOptions.Multiline | RegexOptions.IgnoreCase);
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
                    ibDraws.Add(new IbDrawInfo(iniPath, name, effectiveBody, hash, first, count, ibRes, vb1, isNullIb, []));
                }
                else if (Dx11IniSyntax.ContainsTextureBinding(effectiveBody))
                {
                    IReadOnlyList<string>? assocIbs = null;
                    if (pendingSkinTexIbHashes.Count > 0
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
                    pureTexOverrides.Add(new PureTexOverrideInfo(iniPath, name, effectiveBody, hash, AssociatedSkinTextureIbHashes: assocIbs));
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
                        // DX11 IB wrapper stub (`handling = skip` + `drawindexed = auto`), never a standalone mesh-hiding skip override.
                        ibWrapperHasDrawAutoHashes.Add(hash);
                    }
                    else
                    {
                        skipOnlyOverrides.Add(new PureTexOverrideInfo(iniPath, name, effectiveBody, hash, IsSkipOnly: true));
                    }
                }
                else if (ExtractTopLevelFlagAssignments(effectiveBody).Count > 0)
                {
                    if (HasCommandListSkinTextureRun(effectiveBody))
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
                    pureTexOverrides.Add(new PureTexOverrideInfo(iniPath, name, effectiveBody, hash, IsFlagOnly: true));
                }
                else if (HasCommandListSkinTextureRun(effectiveBody))
                {
                    if (pendingSkinTexGroupConsumed)
                    {
                        pendingSkinTexIbHashes.Clear();
                        pendingSkinTexGroupConsumed = false;
                    }
                    pendingSkinTexIbHashes.Add(hash);
                }
                else if (Regex.IsMatch(effectiveBody, @"^[ \t]*run[ \t]*=[ \t]*CommandList(?!\\(?:ZZMI|PB|SlotFix|RabbitFX|TTL|KatMatcapFX)\\)[A-Za-z0-9_.\-\\]+", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                         && !name.EndsWith("IB", StringComparison.OrdinalIgnoreCase)
                         && !name.EndsWith("Blend", StringComparison.OrdinalIgnoreCase)
                         && !name.EndsWith("Position", StringComparison.OrdinalIgnoreCase)
                         && !name.EndsWith("Texcoord", StringComparison.OrdinalIgnoreCase))
                {
                    // Cross-INI subpart texture/commandlist override omitting `match_first_index = 0`
                    // (e.g. `[TextureOverrideJanedoeSkinHairHairA]` calling `run = CommandListHair` from another INI).
                    pendingSkinTexIbHashes.Clear();
                    pendingSkinTexGroupConsumed = false;
                    ibDraws.Add(new IbDrawInfo(iniPath, name, effectiveBody, hash, 0, null, null, vb1, false, []));
                }
            }
        }

        // Convert IB draw sections whose outer IB wrapper skipped drawing (without `drawindexed = auto`) and whose body has no active draw calls
        // (e.g. commented-out `; drawindexed = ...` in Bag.ini to hide an accessory) into clean IsNullIb skip overrides.
        for (var i = 0; i < ibDraws.Count; i++)
        {
            var d = ibDraws[i];
            if (d.IsNullIb) continue;

            // Convert 0-byte empty .ib files exported by Blender XXMI for hidden subparts (e.g. VelinaBodyB.ib = 0 bytes) into clean IsNullIb skip overrides.
            if (!string.IsNullOrEmpty(d.IndexResource)
                && resourcesByKey.TryGetValue((d.SourceIni, d.IndexResource.ToLowerInvariant()), out var ibKvCheck)
                && ibKvCheck.TryGetValue("filename", out var ibRawCheck))
            {
                var ibVfsCheck = vfs.ResolvePath(Dx11IniSyntax.GetPosixParent(d.SourceIni), ibRawCheck);
                if (ibVfsCheck is not null && vfs.GetEntryLength(ibVfsCheck) == 0)
                {
                    ibDraws[i] = d with { IndexResource = null, IsNullIb = true };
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
                ibDraws[i] = d with { IndexResource = null, IsNullIb = true };
            }
        }

        // Keep genuine standalone skip-only overrides (e.g. FaceShadow / HairShadow) while ignoring DX11 IB wrapper stubs (e.g. HairIB) that share an IB hash with an ibDraw.
        var ibDrawHashes = ibDraws.Select(d => d.Dx11Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        PruneIbDrawHashesFromAssociatedSkinTextures(pureTexOverrides, ibDrawHashes, null);
        foreach (var skipOv in skipOnlyOverrides)
        {
            if (!ibDrawHashes.Contains(skipOv.Dx11Hash))
            {
                pureTexOverrides.Add(skipOv);
            }
        }

        if (anyDx12)
        {
            return new Dx11FrontendIr(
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
        }

        // Also strip sibling compute shaders that share the exact same .hlsl file as a Geometry-Shader text pipeline (e.g. CustomShaderFormatText -> Text.hlsl).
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

        // Parse recognized DX11 ShapeKey/Anim CustomShader sections, 2-stage Live Morph Retargeting, and 2D RWTexture2D baking/HSL compute shaders.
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

        // Compute transitive call-graph reachability so DX11-only [ShaderOverride] post-FX hooks, missing-file dead CustomShaders,
        // and optional DX11 `vs-t0` bone-palette spring physics CS (on mods that already provide complete file-backed VB meshes)
        // degrade cleanly with warnings rather than blocking the entire 3D mod conversion.
        ComputeCallGraphReachability(docs, callableSectionBodies, out var reachableFromActive, out var reachableFromShaderOverride);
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

        // Strip translated DX11 ShapeKey / LiveMorph / GS-Text CustomShaders and any CommandLists referencing missing external DX11 ShaderFixes\help.ini helpers.
        var strippedSections = new HashSet<string>(parsedShapeShaderNames, StringComparer.OrdinalIgnoreCase);
        foreach (var lmName in parsedLiveMorphNames) strippedSections.Add(lmName);
        foreach (var gsName in gsStrippedShaders) strippedSections.Add(gsName);
        foreach (var deadName in deadPostFxShaders) strippedSections.Add(deadName);
        foreach (var physName in strippedBonePhysicsShaders) strippedSections.Add(physName);
        foreach (var lbsName in customLbsSkinShaders) strippedSections.Add(lbsName);
        foreach (var lbsCmd in customLbsStrippedCommandLists) strippedSections.Add(lbsCmd);
        if (strippedBonePhysicsShaders.Count > 0)
        {
            CollectBonePhysicsWrapperCommandLists(docs, strippedBonePhysicsShaders, strippedSections);
        }
        if (customLbsSkinShaders.Count > 0)
        {
            warnings.Add($"已自动识别并升级 DX11 自定义 LBS 蒙皮着色器（{string.Join(", ", customLbsSkinShaders)}）为原生 DX12 v3 PreSkin 管线。");
        }
        CollectUnsupportedPresentCommandLists(docs, strippedSections, extraValidCallableSections);

        if (hasCustomHlsl)
        {
            blockers.Add($"包含自定义 HLSL 着色器（{string.Join(", ", hlslNames)}），需要人工/AI 适配 DX12 管线。");
        }

        // Fill missing texcoord resources and VertexLimitRaise hashes on VB groups via stem match.
        for (var i = 0; i < vbGroups.Count; i++)
        {
            var vg = vbGroups[i];
            var stem = Dx11IniSyntax.ExtractMeshStem(vg.SectionName);
            if (!string.IsNullOrEmpty(stem))
            {
                if (texcoordByStem.TryGetValue(stem, out var tc) && tc.Ini == vg.SourceIni)
                {
                    vg = vg with
                    {
                        TexcoordResource = string.IsNullOrEmpty(vg.TexcoordResource) ? tc.Res : vg.TexcoordResource,
                        TexcoordSectionBody = string.IsNullOrEmpty(vg.TexcoordSectionBody) ? tc.Body : vg.TexcoordSectionBody,
                        TexcoordDx11Hash = tc.Hash
                    };
                }

                if (vlrByStem.TryGetValue((vg.SourceIni, stem.ToLowerInvariant()), out var vlrHash))
                {
                    vg = vg with { VlrDx11Hash = vlrHash };
                }

                vbGroups[i] = vg;
            }
        }

        // Snapshot all `this =` texture-hash sections BEFORE AttachClassicXxmiSiblingTextures consumes named siblings,
        // so shared DX11 texture hashes (e.g. Body & Legs sharing `be85f061`) can be distributed via KnownDx11TextureHashes!
        var allClassicTexByHash = pureTexOverrides
            .Where(p => !p.IsSkipOnly
                        && !p.IsFlagOnly
                        && !Dx11IniSyntax.IsPureNullTextureHideBody(p.Body)
                        && Regex.IsMatch(p.Body, @"^[ \t]*this[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            .GroupBy(p => p.Dx11Hash, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Body, StringComparer.OrdinalIgnoreCase);

        // Attach classic XXMI sibling texture-hash sections (e.g. [TextureOverrideYZHairADiffuse] `this = Resource...`)
        // directly to their parent IB draw (and inherit across subparts sharing the same DX11 IB hash, e.g. HairA -> HairB).
        var attachedClassicXxmiCount = AttachClassicXxmiSiblingTextures(ibDraws, pureTexOverrides);

        // Coalesce multi-INI / multi-section split [TextureOverride] blocks that target the exact same (Dx11Hash, FirstIndex)
        // (e.g. `0.ini` binding textures/RabbitFX and `0Yidhari.ini` binding `ib =` + `drawindexed =`), matching DX11 3DMigoto's
        // sequential execution order while emitting a single unified DX12 [TextureOverride] section.
        CoalesceSplitSameRangeIbDraws(ibDraws, callableSectionBodies);
        var hasAnyZzmiTextureSlot = docs.Any(d => d.Sections.Any(s => Dx11IniSyntax.ZzmiSlotRegex.IsMatch(s.Body)));

        // Do not globally hoist per-form/per-part/transient state flags (e.g. `$whiteActive`, `$ult_active`)
        // that are tested inside draw/texture conditionals, negated (`== 0`) in `[Key*]`/`[Present]`,
        // tracked on the RHS in `[Present]` (`post $prev_ult_state = $ult_active`), or exclusively written
        // by stateful `FlagOnly` trigger sections (which also set non-active state variables).
        FilterHoistableActiveFlags(allActiveFlags, docs, vbGroups, ibDraws, pureTexOverrides);

        return new Dx11FrontendIr(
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
    }

    private static readonly Regex CommandListSkinTextureRunRegex = new(
        @"^[ \t]*(?:(?:pre|post)[ \t]+)?run[ \t]*=[ \t]*CommandListSkinTexture\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool HasCommandListSkinTextureRun(string body) =>
        CommandListSkinTextureRunRegex.IsMatch(body);

    internal static void PruneIbDrawHashesFromAssociatedSkinTextures(
        List<PureTexOverrideInfo> pureTexOverrides,
        HashSet<string> ibDrawHashes,
        Dictionary<PureTexOverrideInfo, ConverterV4.Ast.IniSectionNode>? pureTexSources)
    {
        if (ibDrawHashes.Count == 0) return;
        for (var i = 0; i < pureTexOverrides.Count; i++)
        {
            var pt = pureTexOverrides[i];
            if (pt.AssociatedSkinTextureIbHashes is not { Count: > 0 }) continue;
            var filtered = pt.AssociatedSkinTextureIbHashes
                .Where(h => !ibDrawHashes.Contains(h))
                .ToList();
            if (filtered.Count == pt.AssociatedSkinTextureIbHashes.Count) continue;
            var updated = pt with { AssociatedSkinTextureIbHashes = filtered.Count > 0 ? filtered : null };
            pureTexOverrides[i] = updated;
            if (pureTexSources is not null && pureTexSources.Remove(pt, out var srcSec))
            {
                pureTexSources[updated] = srcSec;
            }
        }
    }

    internal static void FilterHoistableActiveFlags(
        HashSet<string> allActiveFlags,
        IReadOnlyList<ParsedIniDoc> docs,
        IReadOnlyList<VbGroupInfo> vbGroups,
        IReadOnlyList<IbDrawInfo> ibDraws,
        IReadOnlyList<PureTexOverrideInfo> pureTexOverrides)
    {
        if (allActiveFlags.Count == 0) return;

        var keyConditionLines = new List<string>();
        var presentIfLines = new List<string>();
        var presentAssignments = new List<(string Lhs, string Rhs)>();
        foreach (var doc in docs)
        {
            foreach (var (secName, secBody) in doc.Sections)
            {
                if (secName.StartsWith("Key", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var rawLine in secBody.Split(['\r', '\n']))
                    {
                        var trimmed = rawLine.Split(';')[0].Trim();
                        var m = Regex.Match(trimmed, @"^condition[ \t]*=[ \t]*(.+)$", RegexOptions.IgnoreCase);
                        if (m.Success) keyConditionLines.Add(m.Groups[1].Value);
                    }
                }
                else if (secName.Equals("Present", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var rawLine in secBody.Split(['\r', '\n']))
                    {
                        var trimmed = rawLine.Split(';')[0].Trim();
                        if (string.IsNullOrEmpty(trimmed)) continue;
                        if (Regex.IsMatch(trimmed, @"^(?:el)?if\b", RegexOptions.IgnoreCase))
                        {
                            presentIfLines.Add(trimmed);
                        }
                        else
                        {
                            var eq = trimmed.IndexOf('=');
                            if (eq > 0)
                            {
                                var lhs = Regex.Replace(trimmed[..eq].Trim(), @"^(?:pre|post)[ \t]+", string.Empty, RegexOptions.IgnoreCase).Trim();
                                presentAssignments.Add((lhs, trimmed[(eq + 1)..]));
                            }
                        }
                    }
                }
            }
        }

        allActiveFlags.RemoveWhere(flag =>
        {
            if (flag.Equals("$active", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var escaped = Regex.Escape(flag);
            var tokenPattern = @"(?<![A-Za-z0-9_\\])" + escaped + @"(?![A-Za-z0-9_])";

            // 1. Tested in any conditional branch inside IB draws or non-FlagOnly pure-texture overrides.
            var ifTestPattern = @"^[ \t]*(?:el)?if\b[^\r\n]*" + tokenPattern;
            if (ibDraws.Any(d => Regex.IsMatch(d.Body, ifTestPattern, RegexOptions.Multiline | RegexOptions.IgnoreCase))
                || pureTexOverrides.Any(p => !p.IsFlagOnly && Regex.IsMatch(p.Body, ifTestPattern, RegexOptions.Multiline | RegexOptions.IgnoreCase)))
            {
                return true;
            }

            // 2. Tested with a negated/zero comparison (`$flag == 0`, `$flag != 1`, `$flag <= 0`, `$flag < 1`)
            //    in `[Key*]` condition or `[Present]` conditional (transient/blocking state, never presence).
            var zeroCheckPattern =
                @"(?:" + tokenPattern + @"[ \t]*(?:==[ \t]*0(?![0-9.])|!=[ \t]*1(?![0-9.])|<=[ \t]*0(?![0-9.])|<[ \t]*1(?![0-9.]))"
                + @"|(?:(?<![0-9.])0[ \t]*==|(?<![0-9.])1[ \t]*!=|(?<![0-9.])0[ \t]*>=|(?<![0-9.])1[ \t]*>)[ \t]*" + tokenPattern + @")";
            if (keyConditionLines.Any(l => Regex.IsMatch(l, zeroCheckPattern, RegexOptions.IgnoreCase))
                || presentIfLines.Any(l => Regex.IsMatch(l, zeroCheckPattern, RegexOptions.IgnoreCase)))
            {
                return true;
            }

            // 3. Read on the RHS of an assignment to a DIFFERENT variable inside `[Present]`
            //    (e.g. `post $prev_ult_state = $ult_active`), excluding self-decrement countdowns
            //    like `post $ns_Mod_active = $ns_Mod_active - 1`.
            if (presentAssignments.Any(pa =>
                !pa.Lhs.Equals(flag, StringComparison.OrdinalIgnoreCase)
                && Regex.IsMatch(pa.Rhs, tokenPattern, RegexOptions.IgnoreCase)))
            {
                return true;
            }

            // 4. Exclusively written by stateful `FlagOnly` trigger section(s) that also write another non-active variable.
            var setPattern = @"^[ \t]*(?:(?:pre|post)[ \t]+)?(?<![A-Za-z0-9_\\])" + escaped + @"[ \t]*=";
            var writtenInPrimary = vbGroups.Any(v => Regex.IsMatch(v.Body, setPattern, RegexOptions.Multiline | RegexOptions.IgnoreCase))
                || ibDraws.Any(d => Regex.IsMatch(d.Body, setPattern, RegexOptions.Multiline | RegexOptions.IgnoreCase))
                || pureTexOverrides.Any(p => !p.IsFlagOnly && Regex.IsMatch(p.Body, setPattern, RegexOptions.Multiline | RegexOptions.IgnoreCase));
            if (!writtenInPrimary)
            {
                var flagOnlyWriters = pureTexOverrides
                    .Where(p => p.IsFlagOnly && Regex.IsMatch(p.Body, setPattern, RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    .ToList();
                if (flagOnlyWriters.Count > 0
                    && flagOnlyWriters.All(p => ExtractTopLevelFlagAssignments(p.Body).Any(a =>
                        !Dx11IniSyntax.ActiveSetRegex.IsMatch(a))))
                {
                    return true;
                }
            }

            return false;
        });
    }

    public static List<(string IniPath, string BaseDir, string Text)> UnwrapExternalModManagerGuards(
        List<(string IniPath, string BaseDir, string Text)> rawDocs,
        out bool injectedSyntheticActive)
    {
        injectedSyntheticActive = false;
        if (!rawDocs.Any(d => Regex.IsMatch(d.Text, @"\$managed_slot_id\b|\$\\(?:modmanageragl|dmm|dynamicmodmanager|skinselect)\\", RegexOptions.IgnoreCase)))
        {
            return rawDocs;
        }

        var declaredNamespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, _, txt) in rawDocs)
        {
            foreach (var rawLine in txt.Split(['\r', '\n']))
            {
                var line = rawLine.Split(';')[0].Trim();
                if (string.IsNullOrEmpty(line)) continue;
                if (line.StartsWith('[')) break;
                var nsM = Regex.Match(line, @"^namespace\s*=\s*([^\s;]+)$", RegexOptions.IgnoreCase);
                if (nsM.Success)
                {
                    declaredNamespaces.Add(nsM.Groups[1].Value.Trim());
                    break;
                }
            }
        }

        bool IsExternalSlotGuardClause(string clause)
        {
            var c = clause.Trim();
            while (c.StartsWith('(') && c.EndsWith(')') && c.Length >= 2)
            {
                c = c[1..^1].Trim();
            }

            if (Regex.IsMatch(c, @"\$\\(?:modmanageragl|dmm|dynamicmodmanager|skinselect)\\", RegexOptions.IgnoreCase))
            {
                return true;
            }

            var slotM = Regex.Match(
                c,
                @"^(?:\$managed_slot_id\s*[!=]==?\s*\$\\([A-Za-z0-9_.\-\\]+)\\[A-Za-z_][A-Za-z0-9_]*|\$\\([A-Za-z0-9_.\-\\]+)\\[A-Za-z_][A-Za-z0-9_]*\s*[!=]==?\s*\$managed_slot_id)$",
                RegexOptions.IgnoreCase);
            if (slotM.Success)
            {
                var ns = slotM.Groups[1].Success ? slotM.Groups[1].Value : slotM.Groups[2].Value;
                return !declaredNamespaces.Contains(ns);
            }

            return false;
        }

        static bool HasSiblingElseAtSameDepth(string[] lines, int startIfIdx)
        {
            var depth = 0;
            for (var j = startIfIdx + 1; j < lines.Length; j++)
            {
                var t = lines[j].Split(';')[0].Trim();
                if (string.IsNullOrEmpty(t)) continue;
                if (t.StartsWith('[')) break;
                if (Regex.IsMatch(t, @"^if\b", RegexOptions.IgnoreCase))
                {
                    depth++;
                    continue;
                }
                if (Regex.IsMatch(t, @"^(?:elif|else\s+if|else)\b", RegexOptions.IgnoreCase))
                {
                    if (depth == 0) return true;
                    continue;
                }
                if (Regex.IsMatch(t, @"^endif\b", RegexOptions.IgnoreCase))
                {
                    if (depth == 0) return false;
                    depth--;
                }
            }
            return false;
        }

        var hasExistingActiveGlobal = rawDocs.Any(d =>
            Regex.IsMatch(d.Text, @"^[ \t]*global(?:[ \t]+persist)?[ \t]+\$active\b", RegexOptions.Multiline | RegexOptions.IgnoreCase));

        var needsActiveCondition = false;
        var modifiedAny = false;
        var firstModifiedIdx = -1;
        var outDocs = new List<(string IniPath, string BaseDir, string Text)>(rawDocs.Count);

        for (var docIdx = 0; docIdx < rawDocs.Count; docIdx++)
        {
            var (iniPath, baseDir, rawText) = rawDocs[docIdx];
            if (!Regex.IsMatch(rawText, @"\$managed_slot_id\b|\$\\(?:modmanageragl|dmm|dynamicmodmanager|skinselect)\\", RegexOptions.IgnoreCase))
            {
                outDocs.Add((iniPath, baseDir, rawText));
                continue;
            }

            var lines = rawText.Split(["\r\n", "\n"], StringSplitOptions.None);
            var sb = new StringBuilder(rawText.Length);
            var ifUnwrapStack = new Stack<bool>();
            var currentSection = string.Empty;
            var docModified = false;

            for (var i = 0; i < lines.Length; i++)
            {
                var rawLine = lines[i];
                var codeTrim = rawLine.Split(';')[0].Trim();
                if (string.IsNullOrEmpty(codeTrim))
                {
                    sb.AppendLine(rawLine);
                    continue;
                }

                var secM = Regex.Match(codeTrim, @"^\[\s*([^\]\r\n]+?)\s*\]$");
                if (secM.Success)
                {
                    currentSection = secM.Groups[1].Value.Trim();
                    ifUnwrapStack.Clear();
                    sb.AppendLine(rawLine);
                    continue;
                }

                // Strip `global $managed_slot_id = ...` declarations injected by AGL/DMM.
                if (currentSection.Equals("Constants", StringComparison.OrdinalIgnoreCase)
                    && Regex.IsMatch(codeTrim, @"^global(?:\s+persist)?\s+\$managed_slot_id\b", RegexOptions.IgnoreCase))
                {
                    docModified = true;
                    continue;
                }

                // Rewrite `condition = $managed_slot_id == $\modmanageragl\...` in [Key*] sections.
                if (currentSection.StartsWith("Key", StringComparison.OrdinalIgnoreCase))
                {
                    var condM = Regex.Match(codeTrim, @"^condition\s*=\s*(.+)$", RegexOptions.IgnoreCase);
                    if (condM.Success)
                    {
                        var expr = condM.Groups[1].Value.Trim();
                        if (!expr.Contains("||", StringComparison.Ordinal))
                        {
                            var parts = expr.Split("&&").Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
                            var kept = parts.Where(p => !IsExternalSlotGuardClause(p)).ToList();
                            if (kept.Count != parts.Count)
                            {
                                docModified = true;
                                if (kept.Count > 0)
                                {
                                    sb.AppendLine($"condition = {string.Join(" && ", kept)}");
                                }
                                else
                                {
                                    sb.AppendLine("condition = $active == 1");
                                    needsActiveCondition = true;
                                }
                                continue;
                            }
                        }
                    }
                }

                // Unwrap `if $managed_slot_id == $\modmanageragl\...` blocks.
                var ifM = Regex.Match(codeTrim, @"^if\s+(.+)$", RegexOptions.IgnoreCase);
                if (ifM.Success)
                {
                    var expr = ifM.Groups[1].Value.Trim();
                    if (!expr.Contains("||", StringComparison.Ordinal))
                    {
                        var parts = expr.Split("&&").Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
                        var kept = parts.Where(p => !IsExternalSlotGuardClause(p)).ToList();
                        if (kept.Count == 0 && parts.Count > 0)
                        {
                            docModified = true;
                            if (!HasSiblingElseAtSameDepth(lines, i))
                            {
                                ifUnwrapStack.Push(true);
                                continue;
                            }

                            sb.AppendLine("if 1 == 1");
                            ifUnwrapStack.Push(false);
                            continue;
                        }

                        if (kept.Count < parts.Count)
                        {
                            docModified = true;
                            var indent = rawLine[..rawLine.IndexOf("if", StringComparison.OrdinalIgnoreCase)];
                            sb.AppendLine($"{indent}if {string.Join(" && ", kept)}");
                            ifUnwrapStack.Push(false);
                            continue;
                        }
                    }

                    ifUnwrapStack.Push(false);
                    sb.AppendLine(rawLine);
                    continue;
                }

                if (Regex.IsMatch(codeTrim, @"^endif\b", RegexOptions.IgnoreCase))
                {
                    if (ifUnwrapStack.Count > 0 && ifUnwrapStack.Pop())
                    {
                        docModified = true;
                        continue;
                    }
                    sb.AppendLine(rawLine);
                    continue;
                }

                sb.AppendLine(rawLine);
            }

            if (docModified)
            {
                modifiedAny = true;
                if (firstModifiedIdx < 0) firstModifiedIdx = docIdx;
            }
            outDocs.Add((iniPath, baseDir, sb.ToString()));
        }

        if (modifiedAny && needsActiveCondition && !hasExistingActiveGlobal && firstModifiedIdx >= 0)
        {
            var target = outDocs[firstModifiedIdx];
            var appended = target.Text + Environment.NewLine
                + "[Constants]" + Environment.NewLine
                + "global $active = 0" + Environment.NewLine
                + "[Present]" + Environment.NewLine
                + "post $active = 0" + Environment.NewLine;
            outDocs[firstModifiedIdx] = (target.IniPath, target.BaseDir, appended);
            injectedSyntheticActive = true;
        }
        else if (modifiedAny)
        {
            injectedSyntheticActive = hasExistingActiveGlobal;
        }

        return outDocs;
    }

    public static List<(string IniPath, string BaseDir, string Text)> FlattenModNamespaces(
        List<(string IniPath, string BaseDir, string Text)> rawDocs)
    {
        var docNamespaces = new string?[rawDocs.Count];
        var declaredNamespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < rawDocs.Count; i++)
        {
            foreach (var rawLine in rawDocs[i].Text.Split(['\r', '\n']))
            {
                var line = rawLine.Split(';')[0].Trim();
                if (string.IsNullOrEmpty(line)) continue;
                if (line.StartsWith('[')) break;
                var nsM = Regex.Match(line, @"^namespace\s*=\s*([^\s;]+)$", RegexOptions.IgnoreCase);
                if (nsM.Success)
                {
                    var ns = nsM.Groups[1].Value.Trim();
                    docNamespaces[i] = ns;
                    declaredNamespaces.Add(ns);
                    break;
                }
            }
        }

        static string SanitizeNs(string ns) => Regex.Replace(ns, @"[^A-Za-z0-9_]", "_");

        // In 3DMigoto/XXMI, every `.ini` file has its own file-local scope for `global $var` and `[Key*]` even without `namespace =`.
        // When a multi-INI mod has 2+ un-namespaced INIs declaring colliding `global $var` or `[Key*]` names
        // (e.g. `Trigger-body.ini`, `Trigger-body_Texture.ini`, and `face.ini` all declaring `$swapkey0` + `[KeySwap0]`),
        // synthesize a per-file namespace for those colliding docs so their toggles never clobber each other!
        if (rawDocs.Count > 1)
        {
            var varOwners = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            var keyOwners = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            var resOwners = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rawDocs.Count; i++)
            {
                if (!string.IsNullOrEmpty(docNamespaces[i])) continue;
                foreach (var (secName, secBody) in Dx11IniSyntax.ParseSections(rawDocs[i].Text))
                {
                    if (secName.StartsWith("Key", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!keyOwners.TryGetValue(secName, out var list)) keyOwners[secName] = list = [];
                        if (!list.Contains(i)) list.Add(i);
                    }
                    else if (secName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && !secName.Contains('\\'))
                    {
                        if (!resOwners.TryGetValue(secName, out var list)) resOwners[secName] = list = [];
                        if (!list.Contains(i)) list.Add(i);
                    }
                    else if (secName.Equals("Constants", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (Match vm in Regex.Matches(secBody, @"^[ \t]*global[ \t]+(?:persist[ \t]+)?(\$[A-Za-z0-9_]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                        {
                            var vName = vm.Groups[1].Value;
                            if (vName.Equals("$active", StringComparison.OrdinalIgnoreCase)
                                || vName.Equals("$creditinfo", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            if (!varOwners.TryGetValue(vName, out var list)) varOwners[vName] = list = [];
                            if (!list.Contains(i)) list.Add(i);
                        }
                    }
                }
            }

            var collidingDocs = varOwners.Values.Concat(keyOwners.Values).Concat(resOwners.Values)
                .Where(owners => owners.Count > 1)
                .SelectMany(owners => owners)
                .Distinct()
                .ToList();
            foreach (var idx in collidingDocs)
            {
                var stem = SanitizeNs(Path.GetFileNameWithoutExtension(rawDocs[idx].IniPath));
                var synthNs = $"ini{idx}_{stem}";
                docNamespaces[idx] = synthNs;
                declaredNamespaces.Add(synthNs);
            }
        }

        if (declaredNamespaces.Count == 0)
        {
            return rawDocs;
        }

        // Index all Resource / CommandList / CustomShader / Key sections declared inside each namespace.
        var definedInNs = new HashSet<(string NsLower, string KindLower, string LocalLower)>();
        var prefixes = new[] { "Resource", "CommandList", "CustomShader", "Key" };

        for (var i = 0; i < rawDocs.Count; i++)
        {
            var docNs = docNamespaces[i];
            if (string.IsNullOrEmpty(docNs)) continue;
            var nsLower = docNs.ToLowerInvariant();

            foreach (var (secName, _) in Dx11IniSyntax.ParseSections(rawDocs[i].Text))
            {
                if (secName.Contains('\\')) continue;
                foreach (var pfx in prefixes)
                {
                    if (secName.StartsWith(pfx, StringComparison.OrdinalIgnoreCase) && secName.Length > pfx.Length)
                    {
                        var local = secName[pfx.Length..];
                        definedInNs.Add((nsLower, pfx.ToLowerInvariant(), local.ToLowerInvariant()));
                        break;
                    }
                }
            }
        }

        var result = new List<(string IniPath, string BaseDir, string Text)>(rawDocs.Count);
        for (var i = 0; i < rawDocs.Count; i++)
        {
            var (iniPath, baseDir, rawText) = rawDocs[i];
            var docNs = docNamespaces[i];
            var docNsLower = docNs?.ToLowerInvariant();
            var safeDocNs = docNs is not null ? SanitizeNs(docNs) : null;

            var lines = rawText.Split(["\r\n", "\n"], StringSplitOptions.None);
            var sb = new StringBuilder(rawText.Length + 256);
            var sectionLocals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var li = 0; li < lines.Length; li++)
            {
                var rawLine = lines[li];
                var semiIdx = rawLine.IndexOf(';');
                var codePart = semiIdx >= 0 ? rawLine[..semiIdx] : rawLine;
                var commentPart = semiIdx >= 0 ? rawLine[semiIdx..] : string.Empty;
                var trimmedCode = codePart.Trim();

                if (string.IsNullOrEmpty(trimmedCode))
                {
                    sb.AppendLine(rawLine);
                    continue;
                }

                if (Regex.IsMatch(trimmedCode, @"^namespace\s*=", RegexOptions.IgnoreCase))
                {
                    continue;
                }

                var secM = Regex.Match(trimmedCode, @"^\[\s*([^\]\r\n]+?)\s*\]$");
                if (secM.Success)
                {
                    sectionLocals.Clear();
                    for (var scan = li + 1; scan < lines.Length; scan++)
                    {
                        var scanCode = lines[scan].Split(';')[0].Trim();
                        if (scanCode.StartsWith('[')) break;
                        var locM = Regex.Match(scanCode, @"^local\s+\$([A-Za-z_][A-Za-z0-9_]*)\b", RegexOptions.IgnoreCase);
                        if (locM.Success)
                        {
                            sectionLocals.Add(locM.Groups[1].Value);
                        }
                    }

                    var secName = secM.Groups[1].Value.Trim();
                    if (safeDocNs is not null && !secName.Contains('\\'))
                    {
                        foreach (var pfx in prefixes)
                        {
                            if (secName.StartsWith(pfx, StringComparison.OrdinalIgnoreCase)
                                && secName.Length > pfx.Length
                                && !secName.StartsWith($"{pfx}_ns_", StringComparison.OrdinalIgnoreCase))
                            {
                                secName = $"{pfx}_ns_{safeDocNs}_{secName[pfx.Length..]}";
                                break;
                            }
                        }
                    }
                    sb.Append('[').Append(secName).Append(']').AppendLine(commentPart);
                    continue;
                }

                // Never rewrite RHS file paths (`filename =`, `cs =`, `vs =`, `ps =`, `gs =`, `hs =`, `ds =`).
                if (Regex.IsMatch(trimmedCode, @"^(?:filename|cs|vs|ps|gs|hs|ds)\s*=", RegexOptions.IgnoreCase))
                {
                    sb.AppendLine(rawLine);
                    continue;
                }

                // 1. Cross-namespace qualified section/resource identifiers: Resource\Ns\Name, CommandList\Ns\Name, CustomShader\Ns\Name.
                var rewritten = Regex.Replace(
                    codePart,
                    @"\b(Resource|CommandList|CustomShader)\\([A-Za-z0-9_.\-\\]+)\\([^\s\\;,=)\]]+)",
                    m =>
                    {
                        var kind = m.Groups[1].Value;
                        var targetNs = m.Groups[2].Value;
                        var local = m.Groups[3].Value;
                        return declaredNamespaces.Contains(targetNs)
                            ? $"{kind}_ns_{SanitizeNs(targetNs)}_{local}"
                            : m.Value;
                    },
                    RegexOptions.IgnoreCase);

                // 2. Qualified `$\Ns\var` and unqualified namespace-local `$var` (excluding section `local $var`) in one single pass.
                rewritten = Regex.Replace(
                    rewritten,
                    @"\$\\([A-Za-z0-9_.\-\\]+)\\([A-Za-z_][A-Za-z0-9_]*)\b|\$(?!\\)([A-Za-z_][A-Za-z0-9_]*)\b",
                    m =>
                    {
                        if (m.Groups[1].Success)
                        {
                            var targetNs = m.Groups[1].Value;
                            var varName = m.Groups[2].Value.ToLowerInvariant();
                            return declaredNamespaces.Contains(targetNs)
                                ? $"$ns_{SanitizeNs(targetNs).ToLowerInvariant()}_{varName}"
                                : m.Value;
                        }

                        var localVar = m.Groups[3].Value;
                        if (safeDocNs is not null && !sectionLocals.Contains(localVar))
                        {
                            return $"$ns_{safeDocNs.ToLowerInvariant()}_{localVar.ToLowerInvariant()}";
                        }
                        return m.Value;
                    });

                // 3. Unqualified namespace-local ResourceFoo / CommandListBar / CustomShaderBaz references.
                if (safeDocNs is not null && docNsLower is not null)
                {
                    rewritten = Regex.Replace(
                        rewritten,
                        @"(?<![\\A-Za-z0-9_.])(Resource|CommandList|CustomShader)(?!_ns_)(?!\\)([^\s\\;,=)\]]+)(?!\\)",
                        m =>
                        {
                            var kind = m.Groups[1].Value;
                            var local = m.Groups[2].Value;
                            return definedInNs.Contains((docNsLower, kind.ToLowerInvariant(), local.ToLowerInvariant()))
                                ? $"{kind}_ns_{safeDocNs}_{local}"
                                : m.Value;
                        },
                        RegexOptions.IgnoreCase);
                }

                sb.Append(rewritten).AppendLine(commentPart);
            }

            result.Add((iniPath, baseDir, sb.ToString().Replace("\r\n", "\n")));
        }

        return result;
    }

    public static List<VbVariantPair> ExtractVbVariants(
        string body,
        string posSlotRegex = @"^vb0\s*=\s*(?:ref\s+)?([^\s;]+)",
        string blendSlotRegex = @"^vb2\s*=\s*(?:ref\s+)?([^\s;]+)")
    {
        // Walk lines tracking non-DRAW_TYPE if/elif/else conditions and collect vb0 and vb2 branches independently
        // so both combined and split (vb2 block + DRAW_TYPE==1 vb0 block) multi-variant mods pair accurately.
        var posBranches = new List<(string? Cond, string Res)>();
        var blendBranches = new List<(string? Cond, string Res)>();
        var condStack = new Stack<(string Current, List<string> Siblings)>();

        static bool IsDx11Vb0NullCheckClause(string clause) =>
            Regex.IsMatch(clause.Trim(), @"^!?\(?\s*vb0\s*[!=]==?\s*null\s*\)?$", RegexOptions.IgnoreCase);

        static bool IsDx11Vb0IsNullBranch(IEnumerable<string> stackClauses) =>
            stackClauses.Any(c =>
                Regex.IsMatch(c.Trim(), @"^(?:vb0\s*===?\s*null|!\s*\(\s*vb0\s*!==?\s*null\s*\))$", RegexOptions.IgnoreCase));

        static string? StripDrawTypeClause(string clause)
        {
            if (string.IsNullOrWhiteSpace(clause)) return null;
            if (!clause.Contains("DRAW_TYPE", StringComparison.OrdinalIgnoreCase)) return clause.Trim();
            if (clause.Contains("||", StringComparison.Ordinal)) return null;
            var parts = clause.Split(["&&"], StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => !string.IsNullOrEmpty(p) && !p.Contains("DRAW_TYPE", StringComparison.OrdinalIgnoreCase))
                .ToList();
            return parts.Count == 0 ? null : string.Join(" && ", parts);
        }

        string? BuildEffectiveCond()
        {
            var nonDraw = condStack.Reverse()
                .Select(f => StripDrawTypeClause(f.Current))
                .Where(c => !string.IsNullOrWhiteSpace(c)
                    && !IsDx11Vb0NullCheckClause(c!))
                .Select(c => c!)
                .ToList();
            return nonDraw.Count == 0 ? null : string.Join(" && ", nonDraw);
        }

        foreach (var rawLine in body.Split(['\r', '\n']))
        {
            var t = rawLine.Split(';')[0].Trim();
            if (string.IsNullOrEmpty(t)) continue;

            if (t.StartsWith("if ", StringComparison.OrdinalIgnoreCase))
            {
                var expr = t[3..].Trim();
                condStack.Push((expr, [expr]));
                continue;
            }
            if (t.StartsWith("elif ", StringComparison.OrdinalIgnoreCase) || t.StartsWith("else if ", StringComparison.OrdinalIgnoreCase))
            {
                var expr = t.StartsWith("elif", StringComparison.OrdinalIgnoreCase) ? t[5..].Trim() : t[8..].Trim();
                if (condStack.Count > 0)
                {
                    var prev = condStack.Pop();
                    prev.Siblings.Add(expr);
                    condStack.Push((expr, prev.Siblings));
                }
                else
                {
                    condStack.Push((expr, [expr]));
                }
                continue;
            }
            if (t.Equals("else", StringComparison.OrdinalIgnoreCase))
            {
                if (condStack.Count > 0)
                {
                    var prev = condStack.Pop();
                    var negated = string.Join(" && ", prev.Siblings.Select(Dx11IniSyntax.NegateConditionExpr));
                    condStack.Push((negated, prev.Siblings));
                }
                continue;
            }
            if (t.Equals("endif", StringComparison.OrdinalIgnoreCase))
            {
                if (condStack.Count > 0) condStack.Pop();
                continue;
            }

            var vb0m = Regex.Match(t, posSlotRegex, RegexOptions.IgnoreCase);
            if (vb0m.Success)
            {
                if (IsDx11Vb0IsNullBranch(condStack.Select(f => f.Current)))
                {
                    continue;
                }
                var res = vb0m.Groups[1].Value.Trim();
                if (!res.Equals("null", StringComparison.OrdinalIgnoreCase))
                {
                    posBranches.Add((BuildEffectiveCond(), res));
                }
                continue;
            }

            var vb2m = Regex.Match(t, blendSlotRegex, RegexOptions.IgnoreCase);
            if (vb2m.Success)
            {
                var res = vb2m.Groups[1].Value.Trim();
                if (!res.Equals("null", StringComparison.OrdinalIgnoreCase))
                {
                    blendBranches.Add((BuildEffectiveCond(), res));
                }
                continue;
            }
        }

        // Pair each Position branch with its matching Blend branch (exact condition -> suffix match -> single fallback).
        var variants = new List<VbVariantPair>();
        foreach (var (pCond, pRes) in posBranches)
        {
            string? bRes = null;
            var exact = blendBranches.FirstOrDefault(b => string.Equals(b.Cond, pCond, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(exact.Res))
            {
                bRes = exact.Res;
            }
            if (bRes is null)
            {
                var suffixIdx = pRes.IndexOf("Position", StringComparison.OrdinalIgnoreCase);
                if (suffixIdx >= 0)
                {
                    var suffix = pRes[(suffixIdx + "Position".Length)..];
                    var bySuffix = blendBranches.FirstOrDefault(b =>
                    {
                        var bi = b.Res.IndexOf("Blend", StringComparison.OrdinalIgnoreCase);
                        return bi >= 0 && b.Res[(bi + "Blend".Length)..].Equals(suffix, StringComparison.OrdinalIgnoreCase);
                    });
                    if (!string.IsNullOrEmpty(bySuffix.Res)) bRes = bySuffix.Res;
                }
            }
            bRes ??= blendBranches.FirstOrDefault().Res;
            if (string.IsNullOrEmpty(bRes)) continue;

            if (!variants.Any(v =>
                    v.PositionResource.Equals(pRes, StringComparison.OrdinalIgnoreCase)
                    && v.BlendResource.Equals(bRes, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Condition, pCond, StringComparison.OrdinalIgnoreCase)))
            {
                variants.Add(new VbVariantPair(pCond, pRes, bRes));
            }
        }

        // Filter out outer wrapper condition if all variants share only 1 unique (Pos, Blend) pair,
        // UNLESS the VB section only performs conditional `handling = skip` inside an `if` branch (e.g. conditional Ahegao face mesh swap!).
        if (variants.Count == 1)
        {
            var hasConditionalOnlySkip = !Dx11IniSyntax.HasTopLevelHandlingSkip(body)
                && Regex.IsMatch(body, @"^[ \t]*handling[ \t]*=[ \t]*skip\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            return hasConditionalOnlySkip ? variants : [variants[0] with { Condition = null }];
        }

        // Strip common outer guard like `$i == 0 && ` if present on every variant.
        if (variants.Count > 1 && variants.All(v => v.Condition is not null && v.Condition.Contains(" && ")))
        {
            var firstPrefix = variants[0].Condition!.Split(" && ")[0] + " && ";
            if (variants.All(v => v.Condition!.StartsWith(firstPrefix, StringComparison.Ordinal)))
            {
                variants = variants.Select(v => v with { Condition = v.Condition![firstPrefix.Length..] }).ToList();
            }
        }

        return variants;
    }

    public static int AttachClassicXxmiSiblingTextures(
        List<IbDrawInfo> ibDraws,
        List<PureTexOverrideInfo> pureTexOverrides)
    {
        if (ibDraws.Count == 0 || pureTexOverrides.Count == 0) return 0;

        var siblingRegex = new Regex(
            @"^(TextureOverride.+?)\.?(Diffuse|NormalMap|LightMap|MaterialMap|GlowMap\d*|GlowGradient|WengineFx\d*|StockingMap)(\.LOD\d+)?(?:\.\d{3,4})?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        var dbmtCommentRegex = new Regex(
            @"^[ \t]*;[ \t]*([0-9a-f]{8})-(\d+)-(\d+)-(Diffuse(?:Map)?|NormalMap|LightMap|MaterialMap|GlowMap\d*|GlowGradient|WengineFx\d*|StockingMap)\b",
            RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);
        var dottedMipRegex = new Regex(
            @"\.(Diffuse|NormalMap|LightMap|MaterialMap|GlowMap\d*|GlowGradient|WengineFx\d*|StockingMap)\.\d{3,4}$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static string CanonicalizeSiblingSlotKind(string rawKind)
        {
            if (rawKind.Equals("DiffuseMap", StringComparison.OrdinalIgnoreCase)) return "Diffuse";
            if (rawKind.Equals("StockingMap", StringComparison.OrdinalIgnoreCase)
                || rawKind.Equals("GlowGradient", StringComparison.OrdinalIgnoreCase)
                || rawKind.StartsWith("GlowMap", StringComparison.OrdinalIgnoreCase)
                || rawKind.StartsWith("WengineFx", StringComparison.OrdinalIgnoreCase))
            {
                return "GlowMap";
            }
            return rawKind;
        }

        static string NormalizeTexOverrideBodyKey(string body) =>
            string.Join("\n", body.Split(['\r', '\n'])
                .Select(l => l.Split(';')[0].Trim())
                .Where(l => !string.IsNullOrEmpty(l) && !l.StartsWith("hash", StringComparison.OrdinalIgnoreCase)));

        // Index XXMI 1.6+ Fixer dotted mip companions (e.g. `[TextureOverrideAstraYao.BodyA.LightMap.1024]`) by their
        // normalized assignment body so legacy ZZZ 1.0–1.5 un-dotted sections with swapped LightMap/MaterialMap section
        // names (`[TextureOverrideBody1MaterialMap]`) adopt the authoritative ZZZ 1.6+ slot kind when bodies are identical.
        var dottedMipCompanions = new Dictionary<(string SourceIni, string BodyKey), List<(PureTexOverrideInfo Pt, string AuthoritativeSlot)>>();
        foreach (var pt in pureTexOverrides)
        {
            if (pt.IsSkipOnly || pt.IsFlagOnly) continue;
            var dm = dottedMipRegex.Match(pt.SectionName);
            if (!dm.Success) continue;
            var bKey = NormalizeTexOverrideBodyKey(pt.Body).ToLowerInvariant();
            if (string.IsNullOrEmpty(bKey)) continue;
            var mapKey = (pt.SourceIni, bKey);
            if (!dottedMipCompanions.TryGetValue(mapKey, out var list))
            {
                list = [];
                dottedMipCompanions[mapKey] = list;
            }
            list.Add((pt, dm.Groups[1].Value));
        }

        var consumed = new HashSet<PureTexOverrideInfo>();
        foreach (var pt in pureTexOverrides)
        {
            if (pt.IsSkipOnly || pt.IsFlagOnly || consumed.Contains(pt)) continue;

            IbDrawInfo? target = null;
            string? slotKind = null;

            var m = siblingRegex.Match(pt.SectionName);
            if (m.Success)
            {
                var parentName = m.Groups[1].Value.TrimEnd('.') + m.Groups[3].Value;
                var parentCompact = parentName.Replace(".", string.Empty);
                slotKind = CanonicalizeSiblingSlotKind(m.Groups[2].Value);

                target = ibDraws.FirstOrDefault(d =>
                    d.SourceIni == pt.SourceIni
                    && !d.IsNullIb
                    && (d.SectionName.Equals(parentName, StringComparison.OrdinalIgnoreCase)
                        || d.SectionName.Replace(".", string.Empty).Equals(parentCompact, StringComparison.OrdinalIgnoreCase)));

                if (target is null)
                {
                    var stem = Dx11IniSyntax.ExtractMeshStem(parentCompact);
                    if (!string.IsNullOrEmpty(stem))
                    {
                        target = ibDraws.FirstOrDefault(d =>
                            d.SourceIni == pt.SourceIni
                            && !d.IsNullIb
                            && Dx11IniSyntax.ExtractMeshStem(d.SectionName.Replace(".", string.Empty)).Equals(stem, StringComparison.OrdinalIgnoreCase));
                    }
                }

                // Classic XXMI exports ZZZ emissive/glow masks as `[TextureOverride<Char><Part>Glow<Subpart>Diffuse]`
                // (e.g. `[TextureOverrideJaneBodyGlowADiffuse]` / `[TextureOverrideJane.BodyGlowA.Diffuse.1024]`) or
                // `[TextureOverride<Char><Part><Subpart>GlowDiffuse]`. When no separate `<Part>Glow` IB draw exists,
                // strip the `Glow` token to attach it onto `<Part><Subpart>` as `GlowMap` (`Resource\PB\GlowMap`)
                // so vanilla emissive/LED strips do not bleed onto the modded UV.
                if (target is null
                    && slotKind.Equals("Diffuse", StringComparison.OrdinalIgnoreCase))
                {
                    var glowStripped = Regex.Replace(parentCompact, @"Glow(?=[A-Z]?$)", string.Empty, RegexOptions.IgnoreCase);
                    if (!glowStripped.Equals(parentCompact, StringComparison.OrdinalIgnoreCase))
                    {
                        target = ibDraws.FirstOrDefault(d =>
                            d.SourceIni == pt.SourceIni
                            && !d.IsNullIb
                            && (d.SectionName.Replace(".", string.Empty).Equals(glowStripped, StringComparison.OrdinalIgnoreCase)
                                || d.SectionName.Replace(".", string.Empty).Equals(glowStripped + "A", StringComparison.OrdinalIgnoreCase)));

                        if (target is null)
                        {
                            var strippedStem = Dx11IniSyntax.ExtractMeshStem(glowStripped);
                            if (!string.IsNullOrEmpty(strippedStem))
                            {
                                target = ibDraws.FirstOrDefault(d =>
                                    d.SourceIni == pt.SourceIni
                                    && !d.IsNullIb
                                    && Dx11IniSyntax.ExtractMeshStem(d.SectionName.Replace(".", string.Empty)).Equals(strippedStem, StringComparison.OrdinalIgnoreCase));
                            }
                        }

                        if (target is not null)
                        {
                            slotKind = "GlowMap";
                        }
                    }
                }
            }

            if (target is null)
            {
                // DBMT-exported texture overrides annotate their target IB draw in a comment:
                //   ; <dx11IbHash>-<indexCount>-<firstIndex>-<SlotKind>.dds
                var cm = dbmtCommentRegex.Match(pt.Body);
                if (cm.Success && int.TryParse(cm.Groups[3].Value, out var firstIdx))
                {
                    var ibHash = cm.Groups[1].Value;
                    var rawSlot = cm.Groups[4].Value;
                    slotKind = CanonicalizeSiblingSlotKind(rawSlot);

                    target = ibDraws.FirstOrDefault(d =>
                        d.SourceIni == pt.SourceIni
                        && !d.IsNullIb
                        && d.Dx11Hash.Equals(ibHash, StringComparison.OrdinalIgnoreCase)
                        && d.FirstIndex == firstIdx)
                        ?? ibDraws.FirstOrDefault(d =>
                            d.SourceIni == pt.SourceIni
                            && !d.IsNullIb
                            && d.Dx11Hash.Equals(ibHash, StringComparison.OrdinalIgnoreCase));
                }
            }

            if (target is null || slotKind is null) continue;

            if (!dottedMipRegex.IsMatch(pt.SectionName)
                && (slotKind.Equals("LightMap", StringComparison.OrdinalIgnoreCase)
                    || slotKind.Equals("MaterialMap", StringComparison.OrdinalIgnoreCase)))
            {
                var bKey = NormalizeTexOverrideBodyKey(pt.Body).ToLowerInvariant();
                if (!string.IsNullOrEmpty(bKey)
                    && dottedMipCompanions.TryGetValue((pt.SourceIni, bKey), out var comps))
                {
                    var distinctAuthSlots = comps.Select(c => c.AuthoritativeSlot).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (distinctAuthSlots.Count == 1)
                    {
                        slotKind = distinctAuthSlots[0];
                        foreach (var comp in comps)
                        {
                            consumed.Add(comp.Pt);
                        }
                    }
                }
            }
            else if (dottedMipRegex.IsMatch(pt.SectionName))
            {
                var bKey = NormalizeTexOverrideBodyKey(pt.Body).ToLowerInvariant();
                if (!string.IsNullOrEmpty(bKey)
                    && target.SiblingTextures?.Any(t =>
                        t.SlotKind.Equals(slotKind, StringComparison.OrdinalIgnoreCase)
                        && NormalizeTexOverrideBodyKey(t.RawBody).Equals(bKey, StringComparison.OrdinalIgnoreCase)) == true)
                {
                    consumed.Add(pt);
                    continue;
                }
            }

            target.SiblingTextures?.Add((slotKind, pt.Body, pt.Dx11Hash));
            consumed.Add(pt);
        }

        if (consumed.Count == 0) return 0;
        pureTexOverrides.RemoveAll(consumed.Contains);

        // Propagate sibling textures across non-null subparts sharing the same DX11 IB hash (e.g. HairA -> HairB,
        // or shared BodyNormalMap across BodyA/BodyB/BodyC), ONLY for slotKinds that have a single unambiguous
        // provider in the IB group. Multi-material slots (2+ distinct subparts defining different Diffuse/LightMap/
        // MaterialMap) must NOT blindly copy the first subpart (e.g. BodyA) onto unrelated subparts (e.g. BodyC);
        // those are resolved deterministically by PartDrawRange.MaterialGroup after profile matching.
        foreach (var grp in ibDraws.Where(d => !d.IsNullIb).GroupBy(d => (d.SourceIni, Hash: d.Dx11Hash.ToLowerInvariant())))
        {
            var draws = grp.ToList();
            if (draws.Count < 2) continue;

            var slotKinds = draws
                .Where(d => d.SiblingTextures is { Count: > 0 })
                .SelectMany(d => d.SiblingTextures!.Select(t => t.SlotKind))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var slotKind in slotKinds)
            {
                var providers = draws
                    .Where(d => d.SiblingTextures is not null
                                && d.SiblingTextures.Any(t => t.SlotKind.Equals(slotKind, StringComparison.OrdinalIgnoreCase)))
                    .ToList();

                if (providers.Count != 1) continue;

                var entriesToPropagate = providers[0].SiblingTextures!
                    .Where(t => t.SlotKind.Equals(slotKind, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                foreach (var other in draws)
                {
                    if (ReferenceEquals(other, providers[0]) || other.SiblingTextures is null) continue;
                    foreach (var entry in entriesToPropagate)
                    {
                        other.SiblingTextures.Add(entry);
                    }
                }
            }
        }
        return consumed.Count;
    }

    public static void CollectUnsupportedPresentCommandLists(
        List<ParsedIniDoc> docs,
        HashSet<string> strippedOut,
        IEnumerable<string>? extraValidCallableSections = null)
    {
        var definedLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (extraValidCallableSections is not null)
        {
            foreach (var name in extraValidCallableSections)
            {
                if (!string.IsNullOrWhiteSpace(name)) definedLists.Add(name.Trim());
            }
        }
        foreach (var doc in docs)
        {
            foreach (var (sName, _) in doc.Sections)
            {
                if (sName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                    || sName.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
                {
                    definedLists.Add(sName);
                }
            }
        }

        // Seed with any CommandList calling external ShaderFixes\help.ini, AND add any undefined run = <target> directly to strippedOut
        // so dangling single lines (e.g. run = CommandListDrawUITitle) are stripped without discarding valid sibling menu commands.
        foreach (var doc in docs)
        {
            foreach (var (sName, sBody) in doc.Sections)
            {
                if (!sName.Equals("Present", StringComparison.OrdinalIgnoreCase)
                    && !sName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (sName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                    && Regex.IsMatch(sBody, @"ShaderFixes\\help\.ini", RegexOptions.IgnoreCase)
                    && !HasSubstantiveBodyOutsideHelpIni(sBody, strippedOut))
                {
                    strippedOut.Add(sName);
                    continue;
                }

                foreach (Match m in Regex.Matches(sBody, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    var target = m.Groups[1].Value.Trim();
                    if (ExternalLibraryAdapter.IsHandledExternalRunTarget(target))
                    {
                        continue;
                    }
                    if (!definedLists.Contains(target))
                    {
                        strippedOut.Add(target);
                    }
                }
            }
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var doc in docs)
            {
                foreach (var (sName, sBody) in doc.Sections)
                {
                    if (!sName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)) continue;
                    if (strippedOut.Contains(sName)) continue;
                    if (Regex.IsMatch(sBody, @"^[ \t]*(?:drawindexed|draw|ps-t\d+|Resource\\ZZMI\\)\s*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    {
                        continue;
                    }
                    var runTargets = Regex.Matches(sBody, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                        .Select(m => m.Groups[1].Value.Trim())
                        .ToList();
                    if (runTargets.Count > 0
                        && runTargets.All(strippedOut.Contains)
                        && !HasSubstantiveNonRunStatements(sBody))
                    {
                        strippedOut.Add(sName);
                        changed = true;
                    }
                }
            }
        }
    }

    private static bool HasSubstantiveBodyOutsideHelpIni(string sBody, HashSet<string> strippedOut)
    {
        foreach (var raw in sBody.Split(['\r', '\n']))
        {
            var line = raw.Trim();
            var commentIdx = line.IndexOf(';');
            if (commentIdx >= 0) line = line[..commentIdx].Trim();
            if (string.IsNullOrEmpty(line)) continue;
            if (Regex.IsMatch(line, @"^(?:if\b|elif\b|else\b|endif\b|local\s+\$)", RegexOptions.IgnoreCase)) continue;
            if (ExternalLibraryAdapter.ShouldDropExternalStatementLine(line, line, preserveStandardRabbitFxPbrSlots: true)) continue;
            if (Regex.IsMatch(line, @"^\$creditinfo\s*=", RegexOptions.IgnoreCase)) continue;

            var runMatch = Regex.Match(line, @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.IgnoreCase);
            if (runMatch.Success)
            {
                var target = runMatch.Groups[1].Value.Trim();
                if (!strippedOut.Contains(target))
                {
                    return true;
                }
                continue;
            }

            return true;
        }
        return false;
    }

    private static bool HasSubstantiveNonRunStatements(string sBody)
    {
        foreach (var raw in sBody.Split(['\r', '\n']))
        {
            var line = raw.Trim();
            var commentIdx = line.IndexOf(';');
            if (commentIdx >= 0) line = line[..commentIdx].Trim();
            if (string.IsNullOrEmpty(line)) continue;
            if (Regex.IsMatch(line, @"^(?:if\b|elif\b|else\b|endif\b|local\s+\$)", RegexOptions.IgnoreCase)) continue;
            if (Regex.IsMatch(line, @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=", RegexOptions.IgnoreCase)) continue;
            if (ExternalLibraryAdapter.ShouldDropExternalStatementLine(line, line, preserveStandardRabbitFxPbrSlots: true)) continue;
            if (Regex.IsMatch(line, @"^\$creditinfo\s*=", RegexOptions.IgnoreCase)) continue;
            return true;
        }
        return false;
    }

    internal static List<string> ExtractTopLevelFlagAssignments(string body)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Track nested `if` blocks, treating standard ZZMI `if DRAW_TYPE == 1` skinning guards as transparent
        // so part-local presence/form flags like `$whiteActive = 1` inside `if DRAW_TYPE == 1` are preserved
        // on that part's DX12 draw override without leaking to other parts.
        var blockBlocksExtraction = new Stack<bool>();
        var blockedDepth = 0;
        foreach (var raw in body.Split(['\r', '\n']))
        {
            var trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;
            if (Regex.IsMatch(trimmed, @"^if\b", RegexOptions.IgnoreCase))
            {
                var isDrawType1 = Regex.IsMatch(trimmed, @"^if\s+DRAW_TYPE\s*==\s*1\s*$", RegexOptions.IgnoreCase);
                var blocks = !isDrawType1;
                blockBlocksExtraction.Push(blocks);
                if (blocks) blockedDepth++;
                continue;
            }
            if (Regex.IsMatch(trimmed, @"^(?:else|elif)\b", RegexOptions.IgnoreCase))
            {
                if (blockBlocksExtraction.Count > 0)
                {
                    var prevBlocks = blockBlocksExtraction.Pop();
                    var isElifDrawType1 = Regex.IsMatch(trimmed, @"^(?:else\s+if|elif)\s+DRAW_TYPE\s*==\s*1\s*$", RegexOptions.IgnoreCase);
                    var newBlocks = !isElifDrawType1;
                    if (prevBlocks && !newBlocks) blockedDepth--;
                    else if (!prevBlocks && newBlocks) blockedDepth++;
                    blockBlocksExtraction.Push(newBlocks);
                }
                continue;
            }
            if (Regex.IsMatch(trimmed, @"^endif\b", RegexOptions.IgnoreCase))
            {
                if (blockBlocksExtraction.Count > 0 && blockBlocksExtraction.Pop())
                {
                    blockedDepth--;
                }
                continue;
            }
            if (blockedDepth > 0) continue;

            var m = Dx11IniSyntax.TopLevelFlagSetRegex.Match(trimmed);
            if (m.Success && seen.Add(m.Groups[1].Value))
            {
                result.Add($"{m.Groups[1].Value} = {m.Groups[2].Value}");
            }
        }
        return result;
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

    private static void ComputeCallGraphReachability(
        IReadOnlyList<ParsedIniDoc> docs,
        IReadOnlyDictionary<string, string> callableSectionBodies,
        out HashSet<string> reachableFromActive,
        out HashSet<string> reachableFromShaderOverride)
    {
        reachableFromActive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        reachableFromShaderOverride = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void PropagateFromRoots(
            IEnumerable<string> rootBodies,
            IReadOnlyDictionary<string, string> callables,
            HashSet<string> visited)
        {
            var queue = new Queue<string>();
            foreach (var rootBody in rootBodies)
            {
                foreach (Match rm in Regex.Matches(rootBody, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    var tgt = rm.Groups[1].Value.Trim();
                    if (visited.Add(tgt))
                    {
                        queue.Enqueue(tgt);
                    }
                }
            }

            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                if (!callables.TryGetValue(cur, out var body)) continue;
                foreach (Match rm in Regex.Matches(body, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    var tgt = rm.Groups[1].Value.Trim();
                    if (visited.Add(tgt))
                    {
                        queue.Enqueue(tgt);
                    }
                }
            }
        }

        var activeRootBodies = new List<string>();
        var shaderOverrideRootBodies = new List<string>();
        foreach (var doc in docs)
        {
            foreach (var (sName, sBody) in doc.Sections)
            {
                if (sName.Equals("Present", StringComparison.OrdinalIgnoreCase)
                    || sName.StartsWith("Key", StringComparison.OrdinalIgnoreCase)
                    || sName.StartsWith("Preset", StringComparison.OrdinalIgnoreCase)
                    || sName.StartsWith("TextureOverride", StringComparison.OrdinalIgnoreCase))
                {
                    activeRootBodies.Add(sBody);
                }
                else if (sName.StartsWith("ShaderOverride", StringComparison.OrdinalIgnoreCase))
                {
                    shaderOverrideRootBodies.Add(sBody);
                }
            }
        }

        PropagateFromRoots(activeRootBodies, callableSectionBodies, reachableFromActive);
        PropagateFromRoots(shaderOverrideRootBodies, callableSectionBodies, reachableFromShaderOverride);
    }

    private static void CollectBonePhysicsWrapperCommandLists(
        IReadOnlyList<ParsedIniDoc> docs,
        HashSet<string> strippedBonePhysicsShaders,
        HashSet<string> strippedOut)
    {
        foreach (var doc in docs)
        {
            foreach (var (sName, sBody) in doc.Sections)
            {
                if (!sName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase) || strippedOut.Contains(sName))
                {
                    continue;
                }
                if (Regex.IsMatch(sBody, @"^[ \t]*(?:drawindexed|draw|ps-t\d+|Resource\\ZZMI\\)\s*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    continue;
                }
                var runTargets = Regex.Matches(sBody, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                    .Select(m => m.Groups[1].Value.Trim())
                    .ToList();
                if (runTargets.Count > 0 && runTargets.All(strippedBonePhysicsShaders.Contains))
                {
                    strippedOut.Add(sName);
                }
            }
        }
    }

    private static void CoalesceSplitSameRangeIbDraws(
        List<IbDrawInfo> ibDraws,
        Dictionary<string, string> callableSectionBodies)
    {
        if (ibDraws.Count < 2) return;

        bool IsPureSetupOverride(IbDrawInfo d) =>
            !d.IsNullIb
            && string.IsNullOrEmpty(d.IndexResource)
            && !Regex.IsMatch(d.Body, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase)
            && !Dx11IniSyntax.HasTransitiveDrawCall(d.Body, callableSectionBodies);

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

                ibDraws[prim.idx] = prim.draw with
                {
                    Body = mergedBody,
                    IndexCount = mergedCount,
                    InlineVb1Texcoord = mergedVb1,
                    SiblingTextures = mergedSiblings
                };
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

                ibDraws[anchor.idx] = anchor.draw with
                {
                    Body = mergedBody,
                    IndexCount = mergedCount,
                    InlineVb1Texcoord = mergedVb1,
                    SiblingTextures = mergedSiblings
                };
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
}
