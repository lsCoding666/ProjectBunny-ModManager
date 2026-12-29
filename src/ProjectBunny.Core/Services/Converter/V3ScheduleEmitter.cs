using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services.Converter;

internal static class V3ScheduleEmitter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly Regex UnsafeCallerSrcAlphaBlendRegex = new(
        @"^([ \t]*)(?:blend|alpha)(?:\[\d+\])?[ \t]*=[ \t]*[^\r\n;]*\b(?:INV_)?SRC_ALPHA\b[^\r\n]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BareCallerBlendFactorRegex = new(
        @"^(\s*)blend\s*=\s*(.+BLEND_FACTOR.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Sanitizes 3D caller-PSO CustomShaders (no custom PS):
    /// 1. Strips bare SRC_ALPHA/INV_SRC_ALPHA blend directives (ZZZ native character PS does not output opacity in SV_Target0.a).
    /// 2. Scopes bare <c>blend = ... BLEND_FACTOR ...</c> to RT0 (<c>blend[0]</c>/<c>alpha[0]</c>) and disables blending on
    ///    RT1..3 (<c>blend[1..3] = disable</c>) with <c>scope = caller</c>, so Overworld deferred GBuffer / MotionVector targets
    ///    are not blended (which otherwise causes severe TAA/DLSS ghosting trails on translucent heels/accessories).
    /// </summary>
    internal static string SanitizeCallerBlendCustomShader(string body)
    {
        if (string.IsNullOrEmpty(body)
            || (!body.Contains("SRC_ALPHA", StringComparison.OrdinalIgnoreCase)
                && !body.Contains("BLEND_FACTOR", StringComparison.OrdinalIgnoreCase)))
        {
            return body;
        }

        var hasExplicitIndexedBlend = body.Contains("blend[", StringComparison.OrdinalIgnoreCase)
            || body.Contains("write_mask[", StringComparison.OrdinalIgnoreCase);
        var hasScope = Regex.IsMatch(body, @"^\s*scope\s*=", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        var hasAlphaDirective = Regex.IsMatch(body, @"^\s*alpha(?:\[\d+\])?\s*=", RegexOptions.IgnoreCase | RegexOptions.Multiline);

        var lines = body.Split(["\r\n", "\n"], StringSplitOptions.None);
        var output = new List<string>(lines.Length + 6);
        var changed = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith(';'))
            {
                output.Add(line);
                continue;
            }

            if (UnsafeCallerSrcAlphaBlendRegex.IsMatch(line)
                && !line.Contains("BLEND_FACTOR", StringComparison.OrdinalIgnoreCase))
            {
                var indent = line[..(line.Length - trimmed.Length)];
                output.Add($"{indent}; [PB] stripped unsafe caller-PSO SRC_ALPHA blend (causes overworld translucency/DLSS ghosting): {trimmed}");
                changed = true;
                continue;
            }

            if (!hasExplicitIndexedBlend)
            {
                var bfMatch = BareCallerBlendFactorRegex.Match(line);
                if (bfMatch.Success)
                {
                    var indent = bfMatch.Groups[1].Value;
                    var expr = bfMatch.Groups[2].Value.Trim();
                    if (!hasScope)
                    {
                        output.Add($"{indent}scope = caller");
                        hasScope = true;
                    }
                    output.Add($"{indent}blend[0] = {expr}");
                    if (!hasAlphaDirective)
                    {
                        output.Add($"{indent}alpha[0] = {expr}");
                    }
                    output.Add($"{indent}blend[1] = disable");
                    output.Add($"{indent}blend[2] = disable");
                    output.Add($"{indent}blend[3] = disable");
                    changed = true;
                    continue;
                }
            }

            output.Add(line);
        }

        return changed ? string.Join(Environment.NewLine, output) : body;
    }

    public static BuiltPackageInfo EmitPackage(
        ModSourceVfs vfs,
        Dx11MatchedModIr analysis,
        string pkgRoot,
        string shadersDir,
        AutoConvertOptions options,
        HashSet<string>? preservedCbPatchResources = null,
        IReadOnlyDictionary<string, int>? mergedBoneCeilingByDx12IbHash = null,
        bool skipCrossPartAndSo0AstPasses = false)
    {
        var profile = analysis.SelectedProfile!;
        var skin = analysis.SelectedSkin!;
        var meshesDir = Path.Combine(pkgRoot, "PortMeshes");
        var texDir = Path.Combine(pkgRoot, "PortTextures");
        var outShadersDir = Path.Combine(pkgRoot, "shaders");
        Directory.CreateDirectory(meshesDir);
        Directory.CreateDirectory(texDir);
        Directory.CreateDirectory(outShadersDir);

        var modDisplayName = !string.IsNullOrWhiteSpace(options.ModName)
            ? options.ModName.Trim()
            : Path.GetFileNameWithoutExtension(analysis.Report.SourcePath);
        var engineTag = options.EngineVersion == ConverterEngineVersion.V4 ? "v4" : "v3";
        var modId = !string.IsNullOrWhiteSpace(options.ModId)
            ? CharacterProfileService.NormalizeAsciiModId(options.ModId)
            : CharacterProfileService.NormalizeAsciiModId(
                $"{profile.Id}-{modDisplayName}",
                hashSeed: $"{profile.Id}:{modDisplayName}",
                suffix: engineTag);

        // Index all resources & non-HLSL CustomShaders & CommandLists across INIs.
        var allResources = new Dictionary<string, (string IniPath, string BaseDir, string OrigName, Dictionary<string, string> Kv)>(StringComparer.OrdinalIgnoreCase);
        var allCommandLists = new List<(string IniPath, string Name, string Body)>();
        var allBlendCustomShaders = new List<(string IniPath, string Name, string Body)>();
        var allUiOverlayShaders = new List<(string BaseDir, string Name, string Body)>();
        var allKeySections = new List<(string Name, string Body)>();
        var mergedConstantsLines = new List<string>();
        var seenGlobals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rawPresentBodies = new List<string>();

        foreach (var doc in analysis.Inis)
        {
            foreach (var (sName, sBody) in doc.Sections)
            {
                if (sName.Equals("Constants", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var rawLine in sBody.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        var trimmed = rawLine.Trim();
                        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;
                        var gm = Dx11IniSyntax.GlobalDeclRegex.Match(trimmed);
                        if (gm.Success)
                        {
                            if (seenGlobals.Add(gm.Groups[1].Value))
                            {
                                mergedConstantsLines.Add(trimmed);
                            }
                        }
                        else
                        {
                            mergedConstantsLines.Add(trimmed);
                        }
                    }
                }
                else if (sName.Equals("Present", StringComparison.OrdinalIgnoreCase))
                {
                    rawPresentBodies.Add(sBody);
                }
                else if (sName.StartsWith("Key", StringComparison.OrdinalIgnoreCase))
                {
                    if (!ReferencesStrippedSection(sBody, analysis.StrippedSectionNames))
                    {
                        allKeySections.Add((sName, sBody));
                    }
                }
                else if (sName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase))
                {
                    if (!analysis.StrippedSectionNames.Contains(sName))
                    {
                        allCommandLists.Add((doc.RelativePosixPath, sName, sBody));
                    }
                }
                else if (sName.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase)
                         && !analysis.StrippedSectionNames.Contains(sName)
                         && HlslDx12Shim.Is2dUiOverlayShader(sName, sBody))
                {
                    allUiOverlayShaders.Add((doc.BaseDirPosix, sName, sBody));
                }
                else if (sName.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase)
                         && !analysis.StrippedSectionNames.Contains(sName)
                         && !Dx11IniSyntax.HlslShaderBindRegex.IsMatch(sBody))
                {
                    if (!allBlendCustomShaders.Any(x => x.Name.Equals(sName, StringComparison.OrdinalIgnoreCase)))
                    {
                        allBlendCustomShaders.Add((doc.RelativePosixPath, sName, sBody));
                    }
                }
                else if (sName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    allResources[sName] = (doc.RelativePosixPath, doc.BaseDirPosix, sName, Dx11IniSyntax.ParseAssignments(sBody));
                }
            }
        }

        // Identify non-file scratch/UAV resources so illegal DX11 `ScratchOrRwTex = copy CompressedDds` assignments are stripped cleanly.
        var nonFileCopyBlockedResources = new HashSet<string>(
            allResources.Values.Where(r => !r.Kv.ContainsKey("filename")).Select(r => r.OrigName),
            StringComparer.OrdinalIgnoreCase);

        // Identify DX11 2D UI high-slot save/restore resources (`ResourceSaved = ref ps-t127` / `ps-t127 = ref ResourceSaved`).
        // Normalizing high-slot (>= 50) UI restores to `ps-tN = null` avoids emitting unused empty capture sections and keeps
        // `[Present]` compatible even with older `d3d12.dll` builds.
        var uiSavedSlotResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var body in rawPresentBodies.Concat(allCommandLists.Select(c => c.Body)))
        {
            foreach (Match sm in Regex.Matches(
                         body,
                         @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?(Resource[^\s=]+)[ \t]*=[ \t]*ref[ \t]+(?:ps|vs)-t(\d+)\b",
                         RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                var resName = sm.Groups[1].Value.Trim();
                if (int.TryParse(sm.Groups[2].Value, out var slotNum)
                    && slotNum >= 50
                    && nonFileCopyBlockedResources.Contains(resName))
                {
                    uiSavedSlotResources.Add(resName);
                }
            }
        }

        // Identify CommandLists that dispatch custom 2D texture-baking CS (`cs-u*` / `TextureComputeShaders`) so dirty-flagged `[Present]` blocks
        // move onto the Direct command list inside the primary `[CommandList_PreSkin_*]` (keeping `[Present]` 100% pure 2D UI!).
        var computeCommandLists = CollectComputeCommandLists(allCommandLists, analysis.TextureComputeShaders);
        var (mergedPresentLines, deferredPreSkinComputeLines) = PartitionPresentBodies(
            rawPresentBodies,
            analysis.StrippedSectionNames,
            analysis.ShapeKeyPipelines,
            computeCommandLists,
            uiSavedSlotResources);

        // Copy helper for VFS asset -> PortMeshes or PortTextures with deduplicated destination filename.
        var copiedAssets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string CopyAsset(string vfsPath, string subFolder, string outDir)
        {
            if (copiedAssets.TryGetValue(vfsPath, out var existingRel))
            {
                return existingRel;
            }

            var fileName = Path.GetFileName(vfsPath.Replace('/', Path.DirectorySeparatorChar));
            var safeName = Dx11IniSyntax.SanitizeFileName(fileName);
            var candidate = Path.Combine(outDir, safeName);
            if (File.Exists(candidate))
            {
                var stem = Path.GetFileNameWithoutExtension(safeName);
                var ext = Path.GetExtension(safeName);
                var shortHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(vfsPath)))[..6].ToLowerInvariant();
                safeName = $"{stem}_{shortHash}{ext}";
                candidate = Path.Combine(outDir, safeName);
            }

            File.WriteAllBytes(candidate, vfs.ReadBytes(vfsPath));
            var relWin = $@"{subFolder}\{safeName}";
            copiedAssets[vfsPath] = relWin;
            return relWin;
        }

        // Copy Texcoord buffer to PortMeshes\, auto-upgrading legacy ZZZ 1.x/2.x 36-byte Face Texcoord.buf
        // (`COLOR0`[4] + `TEXCOORD0..3`[32]) into ZZZ 3.x 48-byte Face Texcoord.buf (`COLOR0`[4] + `float3(128/255,64/255,0)`[12] + `TEXCOORD0..3`[32]).
        (string RelPath, int EffectiveStride) CopyOrUpgradeTexcoord(string tcVfsPath, int rawTcStride, string partId)
        {
            if (partId.Equals("Face", StringComparison.OrdinalIgnoreCase) && rawTcStride == 36)
            {
                var cacheKey = $"face48:{tcVfsPath}";
                if (copiedAssets.TryGetValue(cacheKey, out var existingRel))
                {
                    return (existingRel, 48);
                }
                var rawTcBytes = vfs.ReadBytes(tcVfsPath);
                if (rawTcBytes.Length > 0 && rawTcBytes.Length % 36 == 0)
                {
                    var upgraded = Dx11AssetUpgrader.UpgradeLegacyFaceTexcoord36To48(rawTcBytes);
                    var safeStem = Dx11IniSyntax.SanitizeFileName(Path.GetFileNameWithoutExtension(tcVfsPath.Replace('/', Path.DirectorySeparatorChar)));
                    var fileName = safeStem + "_v34_48.buf";
                    var candidate = Path.Combine(meshesDir, fileName);
                    if (File.Exists(candidate))
                    {
                        var shortHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tcVfsPath)))[..6].ToLowerInvariant();
                        fileName = $"{safeStem}_{shortHash}_v34_48.buf";
                        candidate = Path.Combine(meshesDir, fileName);
                    }
                    File.WriteAllBytes(candidate, upgraded);
                    var rel = $@"PortMeshes\{fileName}";
                    copiedAssets[cacheKey] = rel;
                    return (rel, 48);
                }
            }
            return (CopyAsset(tcVfsPath, "PortMeshes", meshesDir), rawTcStride);
        }

        var extraConstantsLines = new List<string>();
        var sb = new StringBuilder();
        sb.AppendLine($"; Auto-converted to Project Bunny DX12 v3 Single-PreSkin");
        sb.AppendLine($"; Mod: {modDisplayName} | Character: {profile.DisplayName} | Skin: {skin.DisplayName} (v{skin.GameVersion})");
        sb.AppendLine();

        sb.AppendLine(";;__PB_CONSTANTS_PLACEHOLDER__");

        var definedCallables = new HashSet<string>(
            allCommandLists.Select(c => c.Name)
                .Concat(allUiOverlayShaders.Select(c => c.Name))
                .Concat(allBlendCustomShaders.Select(c => c.Name)),
            StringComparer.OrdinalIgnoreCase);

        if (mergedPresentLines.Count > 0)
        {
            var filteredPresentLines = mergedPresentLines
                .Where(l =>
                {
                    var rm = Regex.Match(l.Split(';')[0].Trim(), @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.IgnoreCase);
                    if (!rm.Success) return true;
                    var tgt = rm.Groups[1].Value.Trim();
                    return definedCallables.Contains(tgt) || tgt.Equals("CommandListSkinTexture", StringComparison.OrdinalIgnoreCase);
                })
                .ToList();
            if (filteredPresentLines.Count > 0)
            {
                var keyWrittenVars = CollectKeyWrittenVariables(allKeySections);
                var persistVars = CollectPersistVariables(mergedConstantsLines);
                filteredPresentLines = DebouncePresentFrameLatches(
                    filteredPresentLines,
                    keyWrittenVars,
                    persistVars,
                    extraConstantsLines,
                    seenGlobals);
                sb.AppendLine("[Present]");
                foreach (var l in filteredPresentLines) sb.AppendLine(l);
                sb.AppendLine();
            }
        }

        foreach (var (kName, kBody) in allKeySections)
        {
            var hasUndefinedRun = Regex.Matches(kBody, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                .Cast<Match>()
                .Select(m => m.Groups[1].Value.Trim())
                .Any(tgt => !definedCallables.Contains(tgt) && !tgt.Equals("CommandListSkinTexture", StringComparison.OrdinalIgnoreCase));
            if (hasUndefinedRun)
            {
                continue;
            }
            sb.AppendLine($"[{kName}]");
            sb.AppendLine(kBody.TrimEnd());
            sb.AppendLine();
        }

        // Detect parts in this skin that share the exact same DX12 IB hash (e.g. Zhu Yuan ShoulderAmmo & HipAmmo both using eeb384da).
        // Shared-IB parts disambiguate via `match_vb1_hash = <hex>` inside `match_indexed_draw = 1` without needing `CheckTextureOverride = vb1`.
        var sharedIbHashesInSkin = skin.Parts
            .Where(p => !string.IsNullOrWhiteSpace(p.Dx12IbHash))
            .GroupBy(p => p.Dx12IbHash.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(p => p.PartId).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool UsesVb1Match(CharacterPartProfile part) =>
            !string.IsNullOrWhiteSpace(part.Dx12Vb1Hash)
            && sharedIbHashesInSkin.Contains(part.Dx12IbHash.ToLowerInvariant());

        string GetDrawMatchHash(CharacterPartProfile part) =>
            UsesVb1Match(part)
                ? part.Dx12Vb1Hash!
                : part.Dx12IbHash;

        void EmitDrawMatchHeaders(StringBuilder dst, CharacterPartProfile part, PartDrawRange? drawRange = null, bool emitInstanceCount = true)
        {
            dst.AppendLine($"hash = {part.Dx12IbHash}");
            if (drawRange is { IndexCount: > 0 })
            {
                dst.AppendLine("match_indexed_draw = 1");
                dst.AppendLine($"match_first_index = {drawRange.FirstIndex}");
                dst.AppendLine($"match_index_count = {drawRange.IndexCount}");
                if (emitInstanceCount)
                {
                    dst.AppendLine($"match_instance_count = {Math.Max(1, drawRange.Instances)}");
                }
            }
            else if (drawRange is not null)
            {
                dst.AppendLine($"match_first_index = {drawRange.FirstIndex}");
                if (emitInstanceCount)
                {
                    dst.AppendLine($"match_instance_count = {Math.Max(1, drawRange.Instances)}");
                }
            }
            if (UsesVb1Match(part))
            {
                dst.AppendLine($"match_vb1_hash = {part.Dx12Vb1Hash}");
            }
        }

        // Arm DX12 IB TextureOverride chain only when emitting standalone without shared pb_core.ini
        // (pb_core.ini owns the single global [ShaderRegex_ArmDrawChain] with CheckTextureOverride = ib).
        if (!options.UseSharedCoreFallbackResources)
        {
            sb.AppendLine("[ShaderRegex_ArmDrawChain]");
            sb.AppendLine("shader_model = ps_6_0");
            sb.AppendLine("CheckTextureOverride = ib");
            sb.AppendLine();
        }

        // Always filter Character Outline PS (6ca74992200d35ca -> filter_index = 2) so 3D draws skip ps-t3..6 on Outline Pass
        // and never fall back from fast ModDrawSrvDirect to slow ModDrawSrvLegacy!
        var emittedFilterHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        sb.AppendLine("[ShaderOverride_PS_CharOutline]");
        sb.AppendLine("hash = 6ca74992200d35ca");
        sb.AppendLine("allow_duplicate_hash = true");
        sb.AppendLine("filter_index = 2");
        sb.AppendLine();
        emittedFilterHashes.Add("6ca74992200d35ca");

        // Emit Face ShaderOverrides if needed by pure texture overrides or Face IB draws.
        var hasFaceMatchedDraw = analysis.MatchedDraws.Any(m => !m.Draw.IsNullIb && m.Part.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase));
        if ((analysis.MatchedPureTextures.Count > 0 || hasFaceMatchedDraw) && skin.ShaderFilters is { Count: > 0 })
        {
            foreach (var sf in skin.ShaderFilters)
            {
                if (!emittedFilterHashes.Add(sf.ShaderHash)) continue;
                sb.AppendLine($"[{sf.Name}]");
                sb.AppendLine($"hash = {sf.ShaderHash}");
                sb.AppendLine("allow_duplicate_hash = true");
                sb.AppendLine($"filter_index = {sf.FilterIndex}");
                sb.AppendLine();
            }

            // Overworld lighting uses separate Face color PS hashes (FaceA/B: b3485ad316a37da4, FaceC: 3725225f05757e50)
            // that are absent from character-menu captures; emit them whenever main-color Face filters (index 3) are used.
            if (skin.ShaderFilters.Any(sf => sf.FilterIndex == 3))
            {
                foreach (var (owName, owHash) in new[]
                         {
                             ("ShaderOverride_PS_Face_b3485a", "b3485ad316a37da4"),
                             ("ShaderOverride_PS_Face_372522", "3725225f05757e50")
                         })
                {
                    if (!emittedFilterHashes.Add(owHash)) continue;
                    sb.AppendLine($"[{owName}]");
                    sb.AppendLine($"hash = {owHash}");
                    sb.AppendLine("allow_duplicate_hash = true");
                    sb.AppendLine("filter_index = 3");
                    sb.AppendLine();
                }
            }
        }

        // Relocate cross-part borrowed sub-draws that explicitly swap `vs-cb1` to another matched part's captured
        // `vs-cb1` (e.g. Ellen BodyA borrowing HairA's `ResourceEllenLegsVB` + `ResourceEllenLegsCB1` to draw bare legs).
        // DX12 cannot swap `vs-cb1` mid-draw, so keeping those draws in the consumer part transforms them with the wrong
        // SkinnedMeshRenderer root-bone matrix (causing hip/thigh clipping). Moving them into the producer part's draw
        // section lets them render with the producer's native `vs-cb1`, `vb0`, `vb1`, `vb2`, and `ib`.
        if (!skipCrossPartAndSo0AstPasses)
        {
            RelocateCrossPartVsCb1BorrowedDraws(analysis.MatchedDraws);
        }

        // Detect cross-part `ResourceX = ref so0` (VB stage) and `ResourceX = copy/ref vb0` (IB draw stage) borrows
        // (e.g. HairA capturing `ResourceEllenLegsVB = copy vb0` so BodyA can draw legs with Body's shader).
        var so0ProducerKeyByAlias = new Dictionary<string, (string PreSkinKey, string PartId)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (draw, part, _, vg) in analysis.MatchedDraws)
        {
            if (part.PreSkin is null) continue;
            var key = part.PreSkin.T0PositionHash.ToLowerInvariant();
            if (vg?.So0AliasResources is { Count: > 0 })
            {
                foreach (var alias in vg.So0AliasResources)
                {
                    so0ProducerKeyByAlias.TryAdd(alias, (key, part.PartId));
                }
            }
            if (!draw.IsNullIb)
            {
                foreach (Match cm in Regex.Matches(draw.Body, @"^[ \t]*(Resource[A-Za-z0-9_.-]+)[ \t]*=[ \t]*(?:copy|ref)[ \t]+(?:vb0|so0)\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    so0ProducerKeyByAlias.TryAdd(cm.Groups[1].Value.Trim(), (key, part.PartId));
                }
            }
        }

        var persistentSkinnedOutKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (draw, _, _, _) in analysis.MatchedDraws)
        {
            if (draw.CrossPartBorrowedDraws is not { Count: > 0 }) continue;
            foreach (var (_, prodPart, _) in draw.CrossPartBorrowedDraws)
            {
                if (prodPart.PreSkin is not null)
                {
                    persistentSkinnedOutKeys.Add(prodPart.PreSkin.T0PositionHash.ToLowerInvariant());
                }
            }
        }
        if (so0ProducerKeyByAlias.Count > 0)
        {
            foreach (var (draw, part, _, _) in analysis.MatchedDraws)
            {
                if (part.PreSkin is null || draw.IsNullIb) continue;
                var consumerKey = part.PreSkin.T0PositionHash.ToLowerInvariant();
                foreach (Match vm in Regex.Matches(draw.Body, @"^[ \t]*vb0[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    var vb0Target = vm.Groups[1].Value.Trim();
                    if (so0ProducerKeyByAlias.TryGetValue(vb0Target, out var prod)
                        && !prod.PreSkinKey.Equals(consumerKey, StringComparison.OrdinalIgnoreCase))
                    {
                        persistentSkinnedOutKeys.Add(prod.PreSkinKey);
                        persistentSkinnedOutKeys.Add(consumerKey);
                    }
                }
            }
        }

        // Deduplicated PreSkin emission keyed by Part.PreSkin.T0PositionHash (supports single & multi-variant VB switching!).
        var emittedPreSkins = new Dictionary<string, EmittedPreSkinInfo>(StringComparer.OrdinalIgnoreCase);
        var flagAssignmentsByDrawHash = analysis.MatchedPureTextures
            .Where(x => x.Override.IsFlagOnly)
            .GroupBy(x => GetDrawMatchHash(x.Part), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.SelectMany(x => Dx11ModFrontend.ExtractTopLevelFlagAssignments(x.Override.Body))
                      .Distinct(StringComparer.OrdinalIgnoreCase)
                      .ToList(),
                StringComparer.OrdinalIgnoreCase);
        var inlinedFlagDrawHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emittedAuxVb1Resources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var emittedAuxIbResources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var allKnownVb1RenameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var allKnownVb2RenameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var neededShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referencedTextureResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var needsOriginalT7 = false;
        var needsFlatNormalMap = false;
        var needsEmptyGlowMap = false;
        var deferredComputeAttached = false;

        // Order PreSkin emission so primary unconditional Body/Legs/Hair PreSkin receives any deferred `[Present]` texture-bake dispatches.
        var orderedPreSkinCandidates = analysis.MatchedDraws
            .OrderBy(m => m.Part.PartId.Equals("Body", StringComparison.OrdinalIgnoreCase) ? 0
                : m.Part.PartId.Equals("Legs", StringComparison.OrdinalIgnoreCase) ? 1
                : m.Part.PartId.Equals("Hair", StringComparison.OrdinalIgnoreCase) ? 2 : 3)
            .ToList();

        foreach (var (draw, part, range, vg) in orderedPreSkinCandidates)
        {
            if (part.PreSkin is null || vg is null || draw.IsNullIb)
            {
                continue;
            }
            var drawHasIb = !string.IsNullOrEmpty(draw.IndexResource)
                || Regex.IsMatch(draw.Body, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (!drawHasIb && !draw.IsSkipOnlyPreSkinProducer)
            {
                continue;
            }

            var variants = vg.Variants.Count > 0
                ? vg.Variants
                : (!string.IsNullOrEmpty(vg.PositionResource) && !string.IsNullOrEmpty(vg.BlendResource)
                    ? [new VbVariantPair(null, vg.PositionResource, vg.BlendResource)]
                    : new List<VbVariantPair>());
            if (variants.Count == 0) continue;

            var preSkinKey = part.PreSkin.T0PositionHash.ToLowerInvariant();
            if (emittedPreSkins.ContainsKey(preSkinKey))
            {
                continue;
            }

            // Validate & collect all variant Position/Blend buffers (supporting ShapeKey/Anim morphed positions!).
            var resolvedVariants = new List<(VbVariantPair Pair, string PosOutName, string BlendOutName, int PosStride, int BlendStride, int VertexCount, int GroupsX, string ShaderFile, List<string> PreSkinMorphRunLines, string BlendVfsPath)>();
            var maxVertexCount = 0;
            var sharedPosStride = 40;

            for (var vi = 0; vi < variants.Count; vi++)
            {
                var vpair = variants[vi];
                var hasShapePipe = analysis.ShapeKeyPipelines.TryGetValue(vpair.PositionResource, out var shapePipe);
                LiveMorphRetargetPipeline? liveMorph = null;
                var hasLiveMorph = analysis.LiveMorphPipelines is not null
                    && analysis.LiveMorphPipelines.TryGetValue(vpair.PositionResource, out liveMorph);
                var actualPosKey = hasLiveMorph
                    ? liveMorph!.BasisPosResource
                    : (hasShapePipe ? shapePipe!.BasePosResource : vpair.PositionResource);

                if (!allResources.TryGetValue(actualPosKey, out var posResInfo)
                    || !allResources.TryGetValue(vpair.BlendResource, out var blendResInfo)
                    || !posResInfo.Kv.TryGetValue("filename", out var posRawFile)
                    || !blendResInfo.Kv.TryGetValue("filename", out var blendRawFile))
                {
                    continue;
                }

                var posVfs = vfs.ResolvePath(posResInfo.BaseDir, posRawFile);
                var blendVfs = vfs.ResolvePath(blendResInfo.BaseDir, blendRawFile);
                if (posVfs is null || blendVfs is null) continue;

                var posStride = posResInfo.Kv.TryGetValue("stride", out var psStr) && int.TryParse(psStr, out var ps) ? ps : 40;
                var blendStride = blendResInfo.Kv.TryGetValue("stride", out var bsStr) && int.TryParse(bsStr, out var bs) ? bs : part.PreSkin.BlendStride;
                var posBytes = vfs.ReadBytes(posVfs);
                var vCount = Math.Max(1, posBytes.Length / Math.Max(1, posStride));
                var gX = (vCount + Math.Max(1, part.PreSkin.ThreadsX) - 1) / Math.Max(1, part.PreSkin.ThreadsX);
                var sFile = blendStride == 4 ? "generic_1bone_skin_dx12.cso" : "generic_lbs_skin_dx12.cso";
                neededShaders.Add(sFile);

                var posRel = CopyAsset(posVfs, "PortMeshes", meshesDir);
                int? effectiveBoneLimit = part.PreSkin.BoneCount;
                if (effectiveBoneLimit is int baseBones
                    && baseBones > 0
                    && mergedBoneCeilingByDx12IbHash is not null
                    && mergedBoneCeilingByDx12IbHash.TryGetValue(part.Dx12IbHash, out var mergedLimit)
                    && mergedLimit > baseBones)
                {
                    effectiveBoneLimit = mergedLimit;
                }
                string blendRel;
                if (blendStride is 8 or 16)
                {
                    var upgradedBlend = Dx11AssetUpgrader.UpgradeCompactBlendTo32(vfs.ReadBytes(blendVfs), blendStride, effectiveBoneLimit);
                    var blendStem = Path.GetFileNameWithoutExtension(Dx11IniSyntax.SanitizeFileName(Path.GetFileName(blendVfs.Replace('/', Path.DirectorySeparatorChar))));
                    var upgradedFileName = $"{blendStem}_32b.buf";
                    var upgradedOutPath = Path.Combine(meshesDir, upgradedFileName);
                    if (File.Exists(upgradedOutPath))
                    {
                        var shortHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(blendVfs)))[..6].ToLowerInvariant();
                        upgradedFileName = $"{blendStem}_{shortHash}_32b.buf";
                        upgradedOutPath = Path.Combine(meshesDir, upgradedFileName);
                    }
                    File.WriteAllBytes(upgradedOutPath, upgradedBlend);
                    blendRel = $@"PortMeshes\{upgradedFileName}";
                    blendStride = 32;
                }
                else if (blendStride == 32 && effectiveBoneLimit is int liveBoneCount && liveBoneCount > 0)
                {
                    var (sanitizedBlend, sanitizedVerts) = Dx11AssetUpgrader.SanitizeBlend32OutOfBounds(vfs.ReadBytes(blendVfs), liveBoneCount);
                    if (sanitizedVerts > 0)
                    {
                        var blendStem = Path.GetFileNameWithoutExtension(Dx11IniSyntax.SanitizeFileName(Path.GetFileName(blendVfs.Replace('/', Path.DirectorySeparatorChar))));
                        var sanitizedFileName = $"{blendStem}_sanitized.buf";
                        var sanitizedOutPath = Path.Combine(meshesDir, sanitizedFileName);
                        if (File.Exists(sanitizedOutPath))
                        {
                            var shortHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(blendVfs)))[..6].ToLowerInvariant();
                            sanitizedFileName = $"{blendStem}_{shortHash}_sanitized.buf";
                            sanitizedOutPath = Path.Combine(meshesDir, sanitizedFileName);
                        }
                        File.WriteAllBytes(sanitizedOutPath, sanitizedBlend);
                        blendRel = $@"PortMeshes\{sanitizedFileName}";
                    }
                    else
                    {
                        blendRel = CopyAsset(blendVfs, "PortMeshes", meshesDir);
                    }
                }
                else
                {
                    blendRel = CopyAsset(blendVfs, "PortMeshes", meshesDir);
                }
                var suffix = variants.Count == 1 ? string.Empty : $"_v{vi + 1}";
                var basePosOutName = $"Resource_{part.PartId}{suffix}_Position";
                var blendOutName = $"Resource_{part.PartId}{suffix}_Blend";
                allKnownVb2RenameMap[vpair.BlendResource] = blendOutName;

                sb.AppendLine($"[{basePosOutName}]");
                sb.AppendLine("type = StructuredBuffer");
                sb.AppendLine($"stride = {posStride}");
                sb.AppendLine($"filename = {posRel}");
                sb.AppendLine();

                sb.AppendLine($"[{blendOutName}]");
                sb.AppendLine("type = StructuredBuffer");
                sb.AppendLine($"stride = {blendStride}");
                sb.AppendLine($"filename = {blendRel}");
                sb.AppendLine();

                var skinInputPosName = basePosOutName;
                var morphRunLines = new List<string>();

                if (liveMorph is not null)
                {
                    var slotDims = new Dictionary<(string Kind, int Slot), (int Elements, int Stride)>();
                    var recoverSrvBindings = new List<(int Slot, string ResName)>();
                    var applySrvBindings = new List<(int Slot, string ResName)>();
                    var restVertexCount = 0;

                    foreach (var (slot, origResName) in liveMorph.RecoverExtraSrvs)
                    {
                        if (!allResources.TryGetValue(origResName, out var extraInfo)
                            || !extraInfo.Kv.TryGetValue("filename", out var extraRawFile))
                        {
                            continue;
                        }
                        var extraVfs = vfs.ResolvePath(extraInfo.BaseDir, extraRawFile);
                        if (extraVfs is null) continue;
                        var extraStride = extraInfo.Kv.TryGetValue("stride", out var esStr) && int.TryParse(esStr, out var es) ? es : 40;
                        var extraBytes = vfs.ReadBytes(extraVfs);
                        var extraElems = Math.Max(1, extraBytes.Length / Math.Max(1, extraStride));
                        if (extraStride == posStride && restVertexCount == 0)
                        {
                            restVertexCount = extraElems;
                        }
                        var extraRel = CopyAsset(extraVfs, "PortMeshes", meshesDir);
                        var outResName = $"Resource_{part.PartId}{suffix}_MorphRecT{slot}";
                        sb.AppendLine($"[{outResName}]");
                        sb.AppendLine("type = StructuredBuffer");
                        sb.AppendLine($"stride = {extraStride}");
                        sb.AppendLine($"filename = {extraRel}");
                        sb.AppendLine();
                        recoverSrvBindings.Add((slot, outResName));
                        slotDims[("t", slot)] = (extraElems, extraStride);
                    }

                    if (restVertexCount <= 0)
                    {
                        restVertexCount = part.PreSkin.OriginalVertexCount is > 0 ? part.PreSkin.OriginalVertexCount.Value : vCount;
                    }
                    slotDims[("t", 0)] = (restVertexCount, posStride);

                    var weightsStride = 4;
                    var weightsCount = Math.Max(1, liveMorph.RecoverDispatch.X);
                    if (allResources.TryGetValue(liveMorph.WeightsResource, out var wInfo))
                    {
                        if (wInfo.Kv.TryGetValue("stride", out var wsStr) && int.TryParse(wsStr, out var ws) && ws > 0)
                        {
                            weightsStride = ws;
                        }
                        if (wInfo.Kv.TryGetValue("filename", out var wRawFile))
                        {
                            var wVfs = vfs.ResolvePath(wInfo.BaseDir, wRawFile);
                            if (wVfs is not null)
                            {
                                var wBytes = vfs.ReadBytes(wVfs);
                                if (wBytes.Length >= weightsStride)
                                {
                                    weightsCount = wBytes.Length / weightsStride;
                                }
                            }
                        }
                    }
                    slotDims[("u", liveMorph.RecoverWeightsUavSlot)] = (weightsCount, weightsStride);

                    foreach (var (slot, origResName) in liveMorph.ApplyExtraSrvs)
                    {
                        if (!allResources.TryGetValue(origResName, out var appInfo)
                            || !appInfo.Kv.TryGetValue("filename", out var appRawFile))
                        {
                            continue;
                        }
                        var appVfs = vfs.ResolvePath(appInfo.BaseDir, appRawFile);
                        if (appVfs is null) continue;
                        var appStride = appInfo.Kv.TryGetValue("stride", out var asStr) && int.TryParse(asStr, out var ast) ? ast : posStride;
                        var appRel = CopyAsset(appVfs, "PortMeshes", meshesDir);
                        var outResName = $"Resource_{part.PartId}{suffix}_MorphAppT{slot}";
                        sb.AppendLine($"[{outResName}]");
                        sb.AppendLine("type = StructuredBuffer");
                        sb.AppendLine($"stride = {appStride}");
                        sb.AppendLine($"filename = {appRel}");
                        sb.AppendLine();
                        applySrvBindings.Add((slot, outResName));
                    }

                    var weightsOutName = $"Resource_{part.PartId}{suffix}_MorphWeights";
                    sb.AppendLine($"[{weightsOutName}]");
                    sb.AppendLine("type = RWStructuredBuffer");
                    sb.AppendLine($"stride = {weightsStride}");
                    sb.AppendLine($"array = {weightsCount}");
                    sb.AppendLine("compute_scope = command_list");
                    sb.AppendLine("compute_full_write = 1");
                    sb.AppendLine();

                    var morphedOutName = $"Resource_{part.PartId}{suffix}_LiveMorphed";
                    sb.AppendLine($"[{morphedOutName}]");
                    sb.AppendLine("type = RWStructuredBuffer");
                    sb.AppendLine($"stride = {posStride}");
                    sb.AppendLine($"array = {vCount}");
                    sb.AppendLine("compute_scope = command_list");
                    sb.AppendLine("compute_full_write = 1");
                    sb.AppendLine();

                    var recoverHlslFile = $"pb_{part.PartId.ToLowerInvariant()}{suffix}_morph_recover_dx12.hlsl";
                    var applyHlslFile = $"pb_{part.PartId.ToLowerInvariant()}{suffix}_morph_apply_dx12.hlsl";
                    var rawRecoverHlsl = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(liveMorph.RecoverHlslVfsPath));
                    var rewrittenRecoverHlsl = HlslDx12Shim.RewriteRecoverHlslForNativeCsT0(rawRecoverHlsl, liveMorph.RecoverTargetSlot, slotDims);
                    File.WriteAllText(Path.Combine(outShadersDir, recoverHlslFile), rewrittenRecoverHlsl, new UTF8Encoding(false));
                    File.WriteAllBytes(Path.Combine(outShadersDir, applyHlslFile), vfs.ReadBytes(liveMorph.ApplyHlslVfsPath));

                    var recoverCsSection = $"CustomShader_{part.PartId}{suffix}_MorphRecover";
                    sb.AppendLine($"[{recoverCsSection}]");
                    sb.AppendLine($@"cs = shaders\{recoverHlslFile}");
                    sb.AppendLine("compute_native_inputs = cs-t0");
                    foreach (var (slot, rName) in recoverSrvBindings)
                    {
                        sb.AppendLine($"cs-t{slot} = {rName}");
                    }
                    sb.AppendLine($"cs-u{liveMorph.RecoverWeightsUavSlot} = {weightsOutName}");
                    sb.AppendLine($"dispatch = {liveMorph.RecoverDispatch.X}, {liveMorph.RecoverDispatch.Y}, {liveMorph.RecoverDispatch.Z}");
                    sb.AppendLine();

                    var applyCsSection = $"CustomShader_{part.PartId}{suffix}_MorphApply";
                    sb.AppendLine($"[{applyCsSection}]");
                    sb.AppendLine($@"cs = shaders\{applyHlslFile}");
                    sb.AppendLine($"cs-t{liveMorph.ApplyBasisSlot} = {basePosOutName}");
                    foreach (var (slot, rName) in applySrvBindings)
                    {
                        sb.AppendLine($"cs-t{slot} = {rName}");
                    }
                    sb.AppendLine($"cs-t{liveMorph.ApplyWeightsSrvSlot} = {weightsOutName}");
                    sb.AppendLine($"cs-u{liveMorph.ApplyResultUavSlot} = {morphedOutName}");
                    sb.AppendLine($"dispatch = {liveMorph.ApplyDispatch.X}, {liveMorph.ApplyDispatch.Y}, {liveMorph.ApplyDispatch.Z}");
                    sb.AppendLine();

                    skinInputPosName = morphedOutName;
                    morphRunLines.Add($"run = {recoverCsSection}");
                    morphRunLines.Add($"run = {applyCsSection}");
                }
                else if (hasShapePipe && shapePipe!.Steps.Count > 0)
                {
                    // Persistent single GPU buffer (do NOT use compute_scope = command_list here: avoids multiplying 12MB+ morph buffers across DX12 command allocators).
                    var morphPosName = $"Resource_{part.PartId}{suffix}_MorphPos";
                    sb.AppendLine($"[{morphPosName}]");
                    sb.AppendLine("type = RWStructuredBuffer");
                    sb.AppendLine($"stride = {posStride}");
                    sb.AppendLine($"array = {vCount}");
                    sb.AppendLine();

                    neededShaders.Add("generic_shapekey_init_dx12.cso");
                    var initShaderName = $"CustomShader_{part.PartId}{suffix}_ShapeInit";
                    sb.AppendLine($"[{initShaderName}]");
                    sb.AppendLine("cs = shaders\\generic_shapekey_init_dx12.cso");
                    sb.AppendLine($"cs-t0 = {basePosOutName}");
                    sb.AppendLine($"cs-u0 = {morphPosName}");
                    sb.AppendLine($"dispatch = {gX}, 1, 1");
                    sb.AppendLine();

                    var emittedShapeResources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var innerMorphLines = new List<string> { $"    run = {initShaderName}" };
                    var initVar = $"$pb_{part.PartId}{suffix}_morph_init";
                    extraConstantsLines.Add($"global {initVar} = 0");
                    var dirtyClauses = new List<string> { $"{initVar} == 0" };
                    var updatePrevLines = new List<string> { $"    {initVar} = 1" };

                    var stepIdx = 0;
                    foreach (var step in shapePipe.Steps)
                    {
                        if (!allResources.TryGetValue(step.ShapeResource, out var skResInfo)
                            || !skResInfo.Kv.TryGetValue("filename", out var skRawFile))
                        {
                            continue;
                        }
                        var skVfs = vfs.ResolvePath(skResInfo.BaseDir, skRawFile);
                        if (skVfs is null) continue;

                        stepIdx++;
                        if (!emittedShapeResources.TryGetValue(step.ShapeResource, out var skOutName))
                        {
                            skOutName = $"Resource_{part.PartId}{suffix}_Shape_{stepIdx}";
                            emittedShapeResources[step.ShapeResource] = skOutName;
                            var skRel = CopyAsset(skVfs, "PortMeshes", meshesDir);
                            sb.AppendLine($"[{skOutName}]");
                            sb.AppendLine("type = StructuredBuffer");
                            sb.AppendLine($"stride = {posStride}");
                            sb.AppendLine($"filename = {skRel}");
                            sb.AppendLine();
                        }

                        var csFile = step.IsAnim ? "generic_shapekey_anim_dx12.cso" : "generic_shapekey_add_dx12.cso";
                        neededShaders.Add(csFile);
                        var skShaderName = $"CustomShader_{part.PartId}{suffix}_{(step.IsAnim ? "Anim" : "Shape")}_{stepIdx}";
                        sb.AppendLine($"[{skShaderName}]");
                        foreach (var preStmt in step.PreStatements)
                        {
                            sb.AppendLine(preStmt);
                        }
                        sb.AppendLine($"x88 = {step.ParamExpr}");
                        sb.AppendLine($"cs = shaders\\{csFile}");
                        sb.AppendLine($"cs-t0 = {basePosOutName}");
                        sb.AppendLine($"cs-t1 = {skOutName}");
                        sb.AppendLine($"cs-u0 = {morphPosName}");
                        sb.AppendLine($"dispatch = {gX}, 1, 1");
                        sb.AppendLine();

                        if (step.IsAnim)
                        {
                            if (!string.IsNullOrWhiteSpace(step.Condition))
                            {
                                dirtyClauses.Add($"({step.Condition})");
                                innerMorphLines.Add($"    if {step.Condition}");
                                innerMorphLines.Add($"        run = {skShaderName}");
                                innerMorphLines.Add("    endif");
                            }
                            else
                            {
                                dirtyClauses.Add("1 == 1");
                                innerMorphLines.Add($"    run = {skShaderName}");
                            }
                        }
                        else
                        {
                            var prevVar = $"$pb_{part.PartId}{suffix}_prev_{stepIdx}";
                            extraConstantsLines.Add($"global {prevVar} = -99999");
                            dirtyClauses.Add($"{step.ParamExpr} != {prevVar}");
                            updatePrevLines.Add($"    {prevVar} = {step.ParamExpr}");

                            if (!string.IsNullOrWhiteSpace(step.Condition))
                            {
                                innerMorphLines.Add($"    if {step.Condition}");
                                innerMorphLines.Add($"        run = {skShaderName}");
                                innerMorphLines.Add("    endif");
                            }
                            else
                            {
                                innerMorphLines.Add($"    if {step.ParamExpr} != 0");
                                innerMorphLines.Add($"        run = {skShaderName}");
                                innerMorphLines.Add("    endif");
                            }
                        }
                    }

                    if (stepIdx > 0)
                    {
                        skinInputPosName = morphPosName;
                        morphRunLines.Add($"if {string.Join(" || ", dirtyClauses)}");
                        morphRunLines.AddRange(innerMorphLines);
                        morphRunLines.AddRange(updatePrevLines);
                        morphRunLines.Add("endif");
                    }
                    else
                    {
                        morphRunLines.Clear();
                    }
                }

                maxVertexCount = Math.Max(maxVertexCount, vCount);
                sharedPosStride = posStride;
                resolvedVariants.Add((vpair, skinInputPosName, blendOutName, posStride, blendStride, vCount, gX, sFile, morphRunLines, blendVfs));
            }

            if (resolvedVariants.Count == 0) continue;

            // Emit Texcoord resource(s) (supporting both single vb1 and conditional multi-variant vb1 like Belle).
            string? texcoordEmitBlock = null;
            string? primaryTexcoordVfs = null;
            var primaryTexcoordStride = 20;
            var preSkinTcRename = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(vg.TexcoordSectionBody))
            {
                var tcMatches = Regex.Matches(vg.TexcoordSectionBody, @"\bvb1\s*=\s*(?:ref\s+)?([^\s;]+)", RegexOptions.IgnoreCase);
                var distinctTcs = tcMatches.Select(m => m.Groups[1].Value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (distinctTcs.Count > 1)
                {
                    var tcRename = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (var ti = 0; ti < distinctTcs.Count; ti++)
                    {
                        var origTc = distinctTcs[ti];
                        if (allResources.TryGetValue(origTc, out var tcInfo) && tcInfo.Kv.TryGetValue("filename", out var tcRawFile))
                        {
                            var tcVfs = vfs.ResolvePath(tcInfo.BaseDir, tcRawFile);
                            if (tcVfs is not null)
                            {
                                var rawTcStride = tcInfo.Kv.TryGetValue("stride", out var tsStr) && int.TryParse(tsStr, out var ts) ? ts : 20;
                                var (tcRel, tcStride) = CopyOrUpgradeTexcoord(tcVfs, rawTcStride, part.PartId);
                                var newTcName = $"Resource_{part.PartId}_v{ti + 1}_Texcoord";
                                tcRename[origTc] = newTcName;
                                preSkinTcRename[origTc] = newTcName;
                                allKnownVb1RenameMap[origTc] = newTcName;
                                sb.AppendLine($"[{newTcName}]");
                                sb.AppendLine("type = Buffer");
                                sb.AppendLine($"stride = {tcStride}");
                                sb.AppendLine($"filename = {tcRel}");
                                sb.AppendLine();
                            }
                        }
                    }

                    if (tcRename.Count > 0)
                    {
                        var tcBlockSb = new StringBuilder();
                        foreach (var line in vg.TexcoordSectionBody.Split(['\r', '\n']))
                        {
                            var t = line.Trim();
                            if (string.IsNullOrEmpty(t) || t.StartsWith(';') || t.StartsWith("hash", StringComparison.OrdinalIgnoreCase)) continue;
                            var rewrittenLine = line;
                            foreach (var (oldTc, newTc) in tcRename)
                            {
                                rewrittenLine = Regex.Replace(rewrittenLine, $@"\b{Regex.Escape(oldTc)}\b", newTc, RegexOptions.IgnoreCase);
                            }
                            tcBlockSb.AppendLine(rewrittenLine.TrimEnd());
                        }
                        texcoordEmitBlock = Dx11IniSyntax.SanitizeUnbalancedControlFlow(tcBlockSb.ToString());
                    }
                }
            }

            if (string.IsNullOrEmpty(texcoordEmitBlock))
            {
                var tcResName = vg.TexcoordResource ?? draw.InlineVb1Texcoord;
                if (!string.IsNullOrEmpty(tcResName)
                    && allResources.TryGetValue(tcResName, out var tcInfo)
                    && tcInfo.Kv.TryGetValue("filename", out var tcRawFile))
                {
                    var tcVfs = vfs.ResolvePath(tcInfo.BaseDir, tcRawFile);
                    if (tcVfs is not null)
                    {
                        var rawTcStride = tcInfo.Kv.TryGetValue("stride", out var tsStr) && int.TryParse(tsStr, out var ts) ? ts : 20;
                        var (tcRel, tcStride) = CopyOrUpgradeTexcoord(tcVfs, rawTcStride, part.PartId);
                        var texcoordOutName = $"Resource_{part.PartId}_Texcoord";
                        preSkinTcRename[tcResName] = texcoordOutName;
                        allKnownVb1RenameMap[tcResName] = texcoordOutName;
                        sb.AppendLine($"[{texcoordOutName}]");
                        sb.AppendLine("type = Buffer");
                        sb.AppendLine($"stride = {tcStride}");
                        sb.AppendLine($"filename = {tcRel}");
                        sb.AppendLine();
                        texcoordEmitBlock = $"vb1 = {texcoordOutName}";
                        primaryTexcoordVfs = tcVfs;
                        primaryTexcoordStride = tcStride;
                    }
                }
            }

            var skinnedOutName = $"Resource_{part.PartId}_SkinnedOut";
            var paletteOutName = $"Resource_{part.PartId}_LivePalette";
            var cmdSection = $"CommandList_PreSkin_{part.PartId}";

            sb.AppendLine($"[{skinnedOutName}]");
            sb.AppendLine("type = RWStructuredBuffer");
            sb.AppendLine($"stride = {sharedPosStride}");
            sb.AppendLine($"array = {maxVertexCount}");
            // Keep transient command_list pooling for meshes <= 4 MB (RecordedStreamBuffers::MaximumBytes) unless
            // cross-part `ref so0` borrows or multi-part skeleton assembly barriers require persistent UAV visibility
            // across command lists.
            var isMergedSkeletonPart = mergedBoneCeilingByDx12IbHash is not null
                && !string.IsNullOrEmpty(part.Dx12IbHash)
                && mergedBoneCeilingByDx12IbHash.ContainsKey(part.Dx12IbHash);
            if (!persistentSkinnedOutKeys.Contains(preSkinKey)
                && !isMergedSkeletonPart
                && (long)maxVertexCount * sharedPosStride <= 4L * 1024 * 1024)
            {
                sb.AppendLine("compute_scope = command_list");
                sb.AppendLine("compute_full_write = 1");
            }
            sb.AppendLine();

            for (var vi = 0; vi < resolvedVariants.Count; vi++)
            {
                var rv = resolvedVariants[vi];
                var csName = resolvedVariants.Count == 1
                    ? $"CustomShader_{part.PartId}_Skin"
                    : $"CustomShader_{part.PartId}_Skin_v{vi + 1}";
                sb.AppendLine($"[{csName}]");
                sb.AppendLine($"cs = shaders\\{rv.ShaderFile}");
                sb.AppendLine($"cs-t0 = {rv.PosOutName}");
                sb.AppendLine($"cs-t1 = {rv.BlendOutName}");
                sb.AppendLine($"cs-t2 = {paletteOutName}");
                sb.AppendLine($"cs-u0 = {skinnedOutName}");
                sb.AppendLine($"dispatch = {rv.GroupsX}, 1, 1");
                sb.AppendLine();
            }

            sb.AppendLine($"[{cmdSection}]");
            var preSkinFlagVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var assignment in vg.ActiveFlags)
            {
                var varName = assignment.Split('=')[0].Trim();
                if (preSkinFlagVars.Add(varName))
                {
                    sb.AppendLine(assignment);
                }
            }
            if (flagAssignmentsByDrawHash.TryGetValue(GetDrawMatchHash(part), out var preSkinExtraFlags))
            {
                foreach (var fl in preSkinExtraFlags)
                {
                    var varName = fl.Split('=')[0].Trim();
                    if (preSkinFlagVars.Add(varName))
                    {
                        sb.AppendLine(fl);
                    }
                }
            }
            if (!deferredComputeAttached && deferredPreSkinComputeLines.Count > 0)
            {
                foreach (var dl in deferredPreSkinComputeLines)
                {
                    sb.AppendLine(dl);
                }
                deferredComputeAttached = true;
            }
            string blendEmitBlock;
            if (resolvedVariants.Count == 1)
            {
                var singleCond = resolvedVariants[0].Pair.Condition;
                if (!string.IsNullOrWhiteSpace(singleCond))
                {
                    sb.AppendLine($"if {singleCond}");
                    foreach (var ml in resolvedVariants[0].PreSkinMorphRunLines)
                    {
                        sb.AppendLine($"    {ml}");
                    }
                    sb.AppendLine($"    run = CustomShader_{part.PartId}_Skin");
                    sb.AppendLine("endif");
                }
                else
                {
                    foreach (var ml in resolvedVariants[0].PreSkinMorphRunLines)
                    {
                        sb.AppendLine(ml);
                    }
                    sb.AppendLine($"run = CustomShader_{part.PartId}_Skin");
                }
                blendEmitBlock = $"vb2 = {resolvedVariants[0].BlendOutName}";
            }
            else
            {
                var blendSb = new StringBuilder();
                for (var vi = 0; vi < resolvedVariants.Count; vi++)
                {
                    var rv = resolvedVariants[vi];
                    var kw = vi == 0 ? "if" : "elif";
                    var cond = string.IsNullOrWhiteSpace(rv.Pair.Condition) ? "1 == 1" : rv.Pair.Condition;
                    sb.AppendLine($"{kw} {cond}");
                    foreach (var ml in rv.PreSkinMorphRunLines)
                    {
                        sb.AppendLine($"    {ml}");
                    }
                    sb.AppendLine($"    run = CustomShader_{part.PartId}_Skin_v{vi + 1}");
                    blendSb.AppendLine($"{kw} {cond}");
                    blendSb.AppendLine($"    vb2 = {rv.BlendOutName}");
                }
                sb.AppendLine("endif");
                blendSb.Append("endif");
                blendEmitBlock = blendSb.ToString();
            }
            sb.AppendLine();

            var effectiveCsHash = GlobalShaderCatalogService.Default.ResolveLatestSkinningCsHash(part.PreSkin.CsHash);
            sb.AppendLine($"[TextureOverride_PreSkin_{part.PartId}]");
            sb.AppendLine($"hash = {part.PreSkin.T0PositionHash}");
            sb.AppendLine($"cs_hash = {effectiveCsHash}");
            sb.AppendLine($"match_cs_t0_hash = {part.PreSkin.T0PositionHash}");
            if (!string.IsNullOrWhiteSpace(part.PreSkin.T1BlendHash))
            {
                sb.AppendLine($"match_cs_t1_hash = {part.PreSkin.T1BlendHash}");
            }
            if (part.PreSkin.BoneCount is > 0)
            {
                sb.AppendLine($"match_cs_bone_count = {part.PreSkin.BoneCount.Value}");
            }
            sb.AppendLine($"cs_palette_srv_slot = {part.PreSkin.PaletteSrvSlot}");
            sb.AppendLine($"cs_preskin_palette_resource = {paletteOutName}");
            sb.AppendLine($"cs_preskin_output_resource = {skinnedOutName}");
            sb.AppendLine($"cs_preskin_command_list = {cmdSection}");
            sb.AppendLine();

            emittedPreSkins[preSkinKey] = new EmittedPreSkinInfo(
                part.PartId,
                skinnedOutName,
                texcoordEmitBlock,
                blendEmitBlock,
                maxVertexCount,
                sharedPosStride,
                resolvedVariants[0].BlendStride,
                primaryTexcoordVfs,
                primaryTexcoordStride,
                resolvedVariants[0].BlendVfsPath,
                preSkinTcRename);
        }

        // Identify resources whose backing file actually exists in VFS (or are valid non-file RWTexture2D/scratch resources),
        // so dangling references to files omitted by the mod author (e.g. missing Tattoo2.dds on cs-t3) rewrite cleanly to `cs-t3 = null` instead of aborting DX12 CS dispatch!
        var validResNames = new HashSet<string>(
            allResources.Values
                .Where(r => !r.Kv.TryGetValue("filename", out var fn) || vfs.ResolvePath(r.BaseDir, fn) is not null)
                .Select(r => r.OrigName),
            StringComparer.OrdinalIgnoreCase);

        // Emit Draw sections for each matched IB draw (supporting single IB, conditional multi-IB, conditional geometry, pure-texture range draws, `ib = null` skip, classic XXMI textures, and cross-part `ref so0` merging!).
        var drawIdx = 0;
        var customShaderBodiesByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, csn, csb) in allBlendCustomShaders) customShaderBodiesByName[csn] = csb;
        var callableBodiesForDraws = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, cln, clb) in allCommandLists) callableBodiesForDraws[cln] = clb;
        foreach (var (csn, csb) in customShaderBodiesByName) callableBodiesForDraws[csn] = csb;
        var knownResNames = validResNames;
        var referencedBlendCustomShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasFaceOutlineFilter = skin.ShaderFilters?.Any(f => f.FilterIndex == 4) == true;
        var modUsesRabbitFx = options.UseSharedCoreFallbackResources
            && analysis.Inis.Any(d => Dx11IniSyntax.RabbitFxRunRegex.IsMatch(d.RawText));
        var rfxRunRx = new Regex(@"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*(CommandList[^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        bool BodyUsesRabbitFxTransitively(string bodyText)
        {
            if (!modUsesRabbitFx || string.IsNullOrWhiteSpace(bodyText)) return false;
            if (Dx11IniSyntax.RabbitFxRunRegex.IsMatch(bodyText)) return true;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var q = new Queue<string>();
            void Enq(string txt)
            {
                foreach (Match rm in rfxRunRx.Matches(txt))
                {
                    var t = rm.Groups[1].Value.Trim();
                    if (callableBodiesForDraws.ContainsKey(t) && seen.Add(t)) q.Enqueue(t);
                    else if (t.StartsWith(@"CommandList\", StringComparison.OrdinalIgnoreCase))
                    {
                        var slash = t.LastIndexOf('\\');
                        if (slash >= 0 && slash + 1 < t.Length)
                        {
                            var shortName = "CommandList" + t[(slash + 1)..];
                            if (callableBodiesForDraws.ContainsKey(shortName) && seen.Add(shortName)) q.Enqueue(shortName);
                        }
                    }
                }
            }
            Enq(bodyText);
            while (q.Count > 0)
            {
                var cur = q.Dequeue();
                if (!callableBodiesForDraws.TryGetValue(cur, out var cb)) continue;
                if (Dx11IniSyntax.RabbitFxRunRegex.IsMatch(cb)) return true;
                Enq(cb);
            }
            return false;
        }

        // Collect all CommandLists transitively reachable from matched 3D [TextureOverride_*] draws so RabbitFX
        // bindings and drawindexed routing apply inside helper CommandLists (e.g. CommandListDrawUpper / CommandListLace)
        // without touching 2D [Present] overlay helpers.
        var draw3dReachableCmdLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (modUsesRabbitFx)
        {
            var rfxCmdQueue = new Queue<string>();
            void Enqueue3dCmds(string bodyText)
            {
                foreach (Match rm in rfxRunRx.Matches(bodyText))
                {
                    var t = rm.Groups[1].Value.Trim();
                    if (callableBodiesForDraws.ContainsKey(t) && draw3dReachableCmdLists.Add(t))
                    {
                        rfxCmdQueue.Enqueue(t);
                    }
                    else if (t.StartsWith(@"CommandList\", StringComparison.OrdinalIgnoreCase))
                    {
                        var slash = t.LastIndexOf('\\');
                        if (slash >= 0 && slash + 1 < t.Length)
                        {
                            var shortName = "CommandList" + t[(slash + 1)..];
                            if (callableBodiesForDraws.ContainsKey(shortName) && draw3dReachableCmdLists.Add(shortName))
                            {
                                rfxCmdQueue.Enqueue(shortName);
                            }
                        }
                    }
                }
            }
            foreach (var (d, _, _, _) in analysis.MatchedDraws)
            {
                if (d.IsNullIb) continue;
                Enqueue3dCmds(d.Body);
                if (d.CrossPartBorrowedDraws is { Count: > 0 })
                {
                    foreach (var (bd, _, _) in d.CrossPartBorrowedDraws)
                    {
                        Enqueue3dCmds(bd.Body);
                    }
                }
            }
            while (rfxCmdQueue.Count > 0)
            {
                var cur = rfxCmdQueue.Dequeue();
                if (callableBodiesForDraws.TryGetValue(cur, out var subBody))
                {
                    Enqueue3dCmds(subBody);
                }
            }
        }

        // Detect CommandLists called exclusively by Face draws (e.g. CommandList_ns_Yuzuha_Face) so their Diffuse bindings route ps == 3 -> ps-t3 and ps == 4 -> ps-t2!
        var faceCalledCmdLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nonFaceCalledCmdLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (d, p, _, _) in analysis.MatchedDraws)
        {
            if (d.IsNullIb) continue;
            var targetSet = p.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase) ? faceCalledCmdLists : nonFaceCalledCmdLists;
            foreach (Match rm in Regex.Matches(d.Body, @"^[ \t]*run[ \t]*=[ \t]*(CommandList[^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                targetSet.Add(rm.Groups[1].Value.Trim());
            }
        }
        faceCalledCmdLists.ExceptWith(nonFaceCalledCmdLists);

        // Detect CommandLists that stage shared PB texture slots (via ZZMI slots or XXMI v1.8.8 `ps-t[Filter...]`)
        // without flushing SetTextures themselves, so callers flush `CommandList\PB\SetTextures` before DrawIndexed.
        var pbSlotSettingCmdLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var drawingCmdLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ttlDrawingHelpers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ttlNeedsCallerMaskHelpers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool HasTransitiveTtlDrawCall(string body, HashSet<string>? visited = null)
        {
            if (string.IsNullOrWhiteSpace(body)) return false;
            if (Dx11IniSyntax.TtlDrawRunRegex.IsMatch(body)) return true;
            visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match rm in Regex.Matches(body, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                var callee = rm.Groups[1].Value.Trim();
                if (visited.Add(callee) && callableBodiesForDraws.TryGetValue(callee, out var calleeBody) && HasTransitiveTtlDrawCall(calleeBody, visited))
                {
                    return true;
                }
            }
            return false;
        }
        static bool HasUnconditionalTopLevelSetTextures(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return false;
            var depth = 0;
            foreach (var rawLine in body.Split('\n'))
            {
                var st = rawLine.Trim();
                if (st.StartsWith("if ", StringComparison.OrdinalIgnoreCase))
                {
                    depth++;
                    continue;
                }
                if (st.Equals("endif", StringComparison.OrdinalIgnoreCase))
                {
                    depth = Math.Max(0, depth - 1);
                    continue;
                }
                if (depth == 0
                    && Regex.IsMatch(st, @"^run[ \t]*=[ \t]*CommandList\\(?:ZZMI|PB)\\SetTextures\b", RegexOptions.IgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
        foreach (var (cmdName, cmdBody) in callableBodiesForDraws)
        {
            if (cmdName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                && (Dx11IniSyntax.ZzmiSlotRegex.IsMatch(cmdBody) || Dx11IniSyntax.PsFilterSlotRegex.IsMatch(cmdBody))
                && !HasUnconditionalTopLevelSetTextures(cmdBody))
            {
                pbSlotSettingCmdLists.Add(cmdName);
            }
            if (Dx11IniSyntax.HasTransitiveDrawCall(cmdBody, callableBodiesForDraws))
            {
                drawingCmdLists.Add(cmdName);
            }
            if (HasTransitiveTtlDrawCall(cmdBody))
            {
                ttlDrawingHelpers.Add(cmdName);
                if (!Regex.IsMatch(cmdBody, @"^[ \t]*Resource\\TTL\\TransparencyTex[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    ttlNeedsCallerMaskHelpers.Add(cmdName);
                }
            }
        }
        // Propagate pbSlotSettingCmdLists transitively so wrapper CommandLists calling slot-staging helpers
        // without flushing SetTextures themselves also mark caller hasPendingPbSlots = true.
        var pbSlotPropagated = true;
        while (pbSlotPropagated)
        {
            pbSlotPropagated = false;
            foreach (var (cmdName, cmdBody) in callableBodiesForDraws)
            {
                if (!cmdName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                    || pbSlotSettingCmdLists.Contains(cmdName)
                    || HasUnconditionalTopLevelSetTextures(cmdBody))
                {
                    continue;
                }
                foreach (Match rm in Regex.Matches(cmdBody, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    if (pbSlotSettingCmdLists.Contains(rm.Groups[1].Value.Trim()))
                    {
                        pbSlotSettingCmdLists.Add(cmdName);
                        pbSlotPropagated = true;
                        break;
                    }
                }
            }
        }

        var pureTexturesByMatchKey = analysis.MatchedPureTextures
            .Where(x => !x.Override.IsSkipOnly && !x.Override.IsFlagOnly)
            .GroupBy(x => GetDrawMatchHash(x.Part), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var realDrawRangeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (d, p, r, _) in analysis.MatchedDraws)
        {
            if (d.IsNullIb || d.IsSkipOnlyPreSkinProducer) continue;
            var hasIb = !string.IsNullOrEmpty(d.IndexResource) || Regex.IsMatch(d.Body, @"^[ \t]*ib[ \t]*=[ \t]*(?!null\b)\S+", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            var pHasReplacedPreSkin = p.PreSkin is not null
                && !string.IsNullOrWhiteSpace(p.PreSkin.T0PositionHash)
                && emittedPreSkins.ContainsKey(p.PreSkin.T0PositionHash.ToLowerInvariant());
            var hasDraw = hasIb
                || Dx11IniSyntax.HasTransitiveDrawCall(d.Body, callableBodiesForDraws)
                || (!pHasReplacedPreSkin && Dx11IniSyntax.ContainsTextureBinding(d.Body));
            if (hasDraw)
            {
                realDrawRangeKeys.Add($"{GetDrawMatchHash(p)}:{r.FirstIndex}:{r.IndexCount}");
            }
        }

        var strippedUnmergedSo0Conditions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var drawSectionsStartPos = sb.Length;
        foreach (var (rawDraw, part, range, vg) in analysis.MatchedDraws)
        {
            var draw = rawDraw;
            drawIdx++;

            // Cleanly hide subparts declared as `ib = null` (e.g. [TextureOverrideYZbodyB] match_first_index = 17364 / ib = null)
            // or skip-only PreSkin producer parts whose borrowed draws render inside the consumer's shader pass.
            if (draw.IsNullIb || draw.IsSkipOnlyPreSkinProducer)
            {
                var skipRangeKey = $"{GetDrawMatchHash(part)}:{range.FirstIndex}:{range.IndexCount}";
                if (realDrawRangeKeys.Contains(skipRangeKey))
                {
                    continue;
                }
                sb.AppendLine($"[TextureOverride_{part.PartId}_{range.SubpartName}_{drawIdx}Draw]");
                EmitDrawMatchHeaders(sb, part, range);
                sb.AppendLine("handling = skip");
                var nullIbDrawHash = GetDrawMatchHash(part);
                if (flagAssignmentsByDrawHash.TryGetValue(nullIbDrawHash, out var nullIbExtraFlags))
                {
                    inlinedFlagDrawHashes.Add(nullIbDrawHash);
                    foreach (var fl in nullIbExtraFlags)
                    {
                        sb.AppendLine(fl);
                    }
                }
                if (draw.IsSkipOnlyPreSkinProducer)
                {
                    var skipFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (vg is not null)
                    {
                        foreach (var assignment in vg.ActiveFlags)
                        {
                            var varName = assignment.Split('=')[0].Trim();
                            if (skipFlags.Add(varName)) sb.AppendLine(assignment);
                        }
                    }
                    foreach (var flag in analysis.ActiveFlagsToInject)
                    {
                        if (skipFlags.Add(flag)) sb.AppendLine($"{flag} = 1");
                    }
                }
                sb.AppendLine();
                continue;
            }

            CrossPartSo0MergePlan? so0MergePlan = null;
            if (so0ProducerKeyByAlias.Count > 0
                && part.PreSkin is not null
                && emittedPreSkins.TryGetValue(part.PreSkin.T0PositionHash.ToLowerInvariant(), out var consumerPreSkin))
            {
                so0MergePlan = Dx11AssetUpgrader.TryBuildCrossPartSo0MergedDraw(
                    vfs,
                    draw,
                    part,
                    range,
                    drawIdx,
                    consumerPreSkin,
                    so0ProducerKeyByAlias,
                    emittedPreSkins,
                    allResources,
                    meshesDir,
                    neededShaders,
                    sb);
            }
            if (!skipCrossPartAndSo0AstPasses && so0MergePlan is null && so0ProducerKeyByAlias.Count > 0)
            {
                // Only strip cross-part `vb0 = <so0Alias>` blocks whose producer has NO emitted persistent SkinnedOut UAV.
                // When the producer HAS an emitted persistent SkinnedOut UAV (e.g. Rina Body borrowing Hair so0 into Body's
                // shader pass to eliminate the Body/Hair lighting seam at the waist), keep the block and dynamically bind
                // vb0/vb3/vb1/vb2/ib in-place during the consumer's draw pass.
                var unbackedSo0Aliases = so0ProducerKeyByAlias
                    .Where(kv => !emittedPreSkins.ContainsKey(kv.Value.PreSkinKey))
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                if (unbackedSo0Aliases.Count > 0)
                {
                    draw = draw with { Body = StripUnmergedSo0BorrowBlocks(draw.Body, unbackedSo0Aliases, strippedUnmergedSo0Conditions) };
                }
            }

            var consumerKeyForSo0 = part.PreSkin?.T0PositionHash.ToLowerInvariant();
            var hasCrossPartDynamicVb0Borrow = so0MergePlan is null
                && so0ProducerKeyByAlias.Count > 0
                && Regex.Matches(draw.Body, @"^[ \t]*vb0[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                    .Cast<Match>()
                    .Any(m => so0ProducerKeyByAlias.TryGetValue(m.Groups[1].Value.Trim(), out var prod)
                        && !prod.PreSkinKey.Equals(consumerKeyForSo0, StringComparison.OrdinalIgnoreCase)
                        && emittedPreSkins.ContainsKey(prod.PreSkinKey));

            var ibRenameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var distinctIbResources = Regex.Matches(draw.Body, @"^[ \t]*ib[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                .Select(m => m.Groups[1].Value.Trim())
                .Where(r => !r.Equals("null", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (distinctIbResources.Count == 0 && !string.IsNullOrEmpty(draw.IndexResource))
            {
                distinctIbResources.Add(draw.IndexResource);
            }

            var isPureTextureRangeDrawPreview = so0MergePlan is null
                && distinctIbResources.Count == 0
                && !Dx11IniSyntax.HasTransitiveDrawCall(draw.Body, callableBodiesForDraws);
            var isConditionalGeometryDrawPreview = !isPureTextureRangeDrawPreview
                && so0MergePlan is null
                && distinctIbResources.Count > 0
                && !Dx11IniSyntax.HasTopLevelAssignment(draw.Body, "ib")
                && !Dx11IniSyntax.HasTopLevelHandlingSkip(draw.Body)
                && (analysis.IbWrapperHasUnconditionalSkipHashes is null || !analysis.IbWrapperHasUnconditionalSkipHashes.Contains(draw.Dx11Hash));

            Dx11AssetUpgrader.SequentialMultiIbMergePlan? multiIbMergePlan = null;
            Dictionary<(int Count, int Start, int Base), (int Count, int Start, int Base)>? drawRemap = null;
            if (so0MergePlan is null && !isConditionalGeometryDrawPreview && !hasCrossPartDynamicVb0Borrow && distinctIbResources.Count > 1)
            {
                multiIbMergePlan = Dx11AssetUpgrader.TryBuildSequentialMultiIbMerge(
                    vfs,
                    draw.Body,
                    part.PartId,
                    range.SubpartName,
                    drawIdx,
                    distinctIbResources,
                    allResources,
                    callableBodiesForDraws,
                    meshesDir,
                    sb);
            }
            if (so0MergePlan is null && multiIbMergePlan is null)
            {
                var sectionDraws = Dx11IniSyntax.CollectDrawCalls(draw.Body, callableBodiesForDraws);

                for (var ibi = 0; ibi < distinctIbResources.Count; ibi++)
                {
                    var srcIbRes = distinctIbResources[ibi];
                    if (!allResources.TryGetValue(srcIbRes, out var ibResInfo)
                        || !ibResInfo.Kv.TryGetValue("filename", out var ibRawFile))
                    {
                        continue;
                    }

                    var ibVfs = vfs.ResolvePath(ibResInfo.BaseDir, ibRawFile);
                    if (ibVfs is null) continue;

                    var srcFmt = (ibResInfo.Kv.TryGetValue("format", out var fmt) ? fmt : "dxgi_format_r32_uint")
                        .ToLowerInvariant()
                        .Replace("dxgi_format_", string.Empty);
                    var rawIbBytes = vfs.ReadBytes(ibVfs);

                    // For multi-IB sections, keep exact in-place index layout to preserve all conditional branch offsets.
                    var drawsForConvert = distinctIbResources.Count > 1 ? new List<(int, int, int)>() : sectionDraws;
                    var (outIbBytes, outFmt, remap) = Dx11AssetUpgrader.ConvertIndexBuffer(rawIbBytes, srcFmt, drawsForConvert);
                    if (distinctIbResources.Count == 1) drawRemap = remap;

                    var suffix = distinctIbResources.Count == 1 ? string.Empty : $"_v{ibi + 1}";
                    var ibFileName = $"{part.PartId}_{range.SubpartName}_{drawIdx}{suffix}.ib";
                    File.WriteAllBytes(Path.Combine(meshesDir, ibFileName), outIbBytes);
                    var ibOutResName = $"Resource_{part.PartId}_{range.SubpartName}_{drawIdx}{suffix}_Index";
                    ibRenameMap[srcIbRes] = ibOutResName;

                    sb.AppendLine($"[{ibOutResName}]");
                    sb.AppendLine("type = Buffer");
                    sb.AppendLine($"format = DXGI_FORMAT_{outFmt.ToUpperInvariant()}");
                    sb.AppendLine($"filename = PortMeshes\\{ibFileName}");
                    sb.AppendLine();
                }
            }

            var hasT7InDraw = Regex.IsMatch(draw.Body, @"^[ \t]*ps-t7[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (hasT7InDraw) needsOriginalT7 = true;

            var hasAnyDrawTextures = Dx11IniSyntax.ContainsTextureBinding(draw.Body)
                || (draw.SiblingTextures is { Count: > 0 })
                || (vg?.ExtraTextureBindings is { Count: > 0 })
                || pureTexturesByMatchKey.ContainsKey(GetDrawMatchHash(part));

            var hasReplacedPreSkin = part.PreSkin is not null
                && !string.IsNullOrWhiteSpace(part.PreSkin.T0PositionHash)
                && emittedPreSkins.ContainsKey(part.PreSkin.T0PositionHash.ToLowerInvariant());

            // When this part's PreSkin VB0 was replaced by a custom mod mesh, a subpart section with no
            // replacement IB and no explicit drawindexed (e.g. XXMI empty/deleted BodyB stub skipped in DX11
            // by outer Blend `handling = skip`) MUST be skipped cleanly — emitting a fallback vanilla
            // `drawindexed = range.IndexCount, range.FirstIndex, 0` indexes the mod's incompatible SkinnedOut
            // vertices and stretches exploded geometry across the character (e.g. Remielle BodyB ribbon).
            var isReplacedPreSkinEmptySubpartSkip = hasReplacedPreSkin
                && so0MergePlan is null
                && distinctIbResources.Count == 0
                && !Dx11IniSyntax.HasTransitiveDrawCall(draw.Body, callableBodiesForDraws);

            var isSkipOnlyRangeDraw = (so0MergePlan is null
                && distinctIbResources.Count == 0
                && !hasAnyDrawTextures
                && !Dx11IniSyntax.HasTransitiveDrawCall(draw.Body, callableBodiesForDraws)
                && Regex.IsMatch(draw.Body, @"^[ \t]*handling[ \t]*=[ \t]*skip\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                || (isReplacedPreSkinEmptySubpartSkip && (draw.CrossPartBorrowedDraws is null || draw.CrossPartBorrowedDraws.Count == 0));

            if (isSkipOnlyRangeDraw)
            {
                var skipRangeKey = $"{GetDrawMatchHash(part)}:{range.FirstIndex}:{range.IndexCount}";
                if (realDrawRangeKeys.Contains(skipRangeKey))
                {
                    continue;
                }
                sb.AppendLine($"[TextureOverride_{part.PartId}_{range.SubpartName}_{drawIdx}Draw]");
                EmitDrawMatchHeaders(sb, part, range);
                if (isReplacedPreSkinEmptySubpartSkip)
                {
                    sb.AppendLine("handling = skip");
                    var skipFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (vg is not null)
                    {
                        foreach (var assignment in vg.ActiveFlags)
                        {
                            var varName = assignment.Split('=')[0].Trim();
                            if (skipFlags.Add(varName)) sb.AppendLine(assignment);
                        }
                    }
                    foreach (var flag in analysis.ActiveFlagsToInject)
                    {
                        if (skipFlags.Add(flag)) sb.AppendLine($"{flag} = 1");
                    }
                    var skipDrawHash = GetDrawMatchHash(part);
                    if (flagAssignmentsByDrawHash.TryGetValue(skipDrawHash, out var skipExtraFlags))
                    {
                        inlinedFlagDrawHashes.Add(skipDrawHash);
                        foreach (var fl in skipExtraFlags)
                        {
                            var varName = fl.Split('=')[0].Trim();
                            if (skipFlags.Add(varName)) sb.AppendLine(fl);
                        }
                    }
                }
                else
                {
                    sb.AppendLine(BuildCleanSkipBody(draw.Body, analysis.StrippedSectionNames));
                }
                sb.AppendLine();
                continue;
            }

            var isPureTextureRangeDraw = so0MergePlan is null
                && distinctIbResources.Count == 0
                && !Dx11IniSyntax.HasTransitiveDrawCall(draw.Body, callableBodiesForDraws)
                && !hasReplacedPreSkin;

            var isConditionalGeometryDraw = !isPureTextureRangeDraw
                && so0MergePlan is null
                && distinctIbResources.Count > 0
                && !Dx11IniSyntax.HasTopLevelAssignment(draw.Body, "ib")
                && !Dx11IniSyntax.HasTopLevelHandlingSkip(draw.Body)
                && (analysis.IbWrapperHasUnconditionalSkipHashes is null || !analysis.IbWrapperHasUnconditionalSkipHashes.Contains(draw.Dx11Hash));

            // Materialize index buffer resources for any cross-part borrowed `copy so0` draws that will render
            // mid-section inside this consumer shader pass via per-draw IA override.
            var preparedBorrowedDraws = new List<(IbDrawInfo Draw, CharacterPartProfile ProducerPart, EmittedPreSkinInfo ProdPs, Dictionary<string, string> IbRenameMap, Dictionary<(int Count, int Start, int Base), (int Count, int Start, int Base)>? DrawRemap)>();
            if (draw.CrossPartBorrowedDraws is { Count: > 0 })
            {
                for (var bi = 0; bi < draw.CrossPartBorrowedDraws.Count; bi++)
                {
                    var (bDraw, bProdPart, bProdRange) = draw.CrossPartBorrowedDraws[bi];
                    if (bProdPart.PreSkin is null
                        || !emittedPreSkins.TryGetValue(bProdPart.PreSkin.T0PositionHash.ToLowerInvariant(), out var prodPs))
                    {
                        continue;
                    }

                    var bIbRenameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    Dictionary<(int Count, int Start, int Base), (int Count, int Start, int Base)>? bDrawRemap = null;
                    var bDistinctIbs = Regex.Matches(bDraw.Body, @"^[ \t]*ib[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                        .Select(m => m.Groups[1].Value.Trim())
                        .Where(r => !r.Equals("null", StringComparison.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (bDistinctIbs.Count == 0 && !string.IsNullOrEmpty(bDraw.IndexResource))
                    {
                        bDistinctIbs.Add(bDraw.IndexResource);
                    }

                    var bSectionDraws = Dx11IniSyntax.CollectDrawCalls(bDraw.Body, callableBodiesForDraws);
                    for (var ibi = 0; ibi < bDistinctIbs.Count; ibi++)
                    {
                        var srcIbRes = bDistinctIbs[ibi];
                        if (!allResources.TryGetValue(srcIbRes, out var ibResInfo)
                            || !ibResInfo.Kv.TryGetValue("filename", out var ibRawFile))
                        {
                            continue;
                        }
                        var ibVfs = vfs.ResolvePath(ibResInfo.BaseDir, ibRawFile);
                        if (ibVfs is null) continue;

                        var srcFmt = (ibResInfo.Kv.TryGetValue("format", out var fmt) ? fmt : "dxgi_format_r32_uint")
                            .ToLowerInvariant()
                            .Replace("dxgi_format_", string.Empty);
                        var rawIbBytes = vfs.ReadBytes(ibVfs);
                        var drawsForConvert = bDistinctIbs.Count > 1 ? new List<(int, int, int)>() : bSectionDraws;
                        var (outIbBytes, outFmt, remap) = Dx11AssetUpgrader.ConvertIndexBuffer(rawIbBytes, srcFmt, drawsForConvert);
                        if (bDistinctIbs.Count == 1) bDrawRemap = remap;

                        var bSuffix = bDistinctIbs.Count == 1 ? string.Empty : $"_v{ibi + 1}";
                        var ibFileName = $"{bProdPart.PartId}_{bProdRange.SubpartName}_{drawIdx}_borrowed{bi + 1}{bSuffix}.ib";
                        File.WriteAllBytes(Path.Combine(meshesDir, ibFileName), outIbBytes);
                        var ibOutResName = $"Resource_{bProdPart.PartId}_{bProdRange.SubpartName}_{drawIdx}_Borrowed{bi + 1}{bSuffix}_Index";
                        bIbRenameMap[srcIbRes] = ibOutResName;

                        sb.AppendLine($"[{ibOutResName}]");
                        sb.AppendLine("type = Buffer");
                        sb.AppendLine($"format = {outFmt}");
                        sb.AppendLine($@"filename = PortMeshes\{ibFileName}");
                        sb.AppendLine();
                    }

                    preparedBorrowedDraws.Add((bDraw, bProdPart, prodPs, bIbRenameMap, bDrawRemap));
                }
            }

            // Materialize auxiliary per-subdraw `vb1 = Resource...` Texcoord buffers (e.g. high-res UV overlays like
            // ChestUV / GarmentUV / ZipUV that switch UV buffers between drawindexed calls within the same IB override).
            Dictionary<string, string>? drawVb1RenameMap = null;
            if (so0MergePlan is null)
            {
                EmittedPreSkinInfo? drawPsInfo = null;
                if (part.PreSkin is not null)
                {
                    emittedPreSkins.TryGetValue(part.PreSkin.T0PositionHash.ToLowerInvariant(), out drawPsInfo);
                }
                var vb1Matches = Regex.Matches(draw.Body, @"^[ \t]*vb1[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (vb1Matches.Count > 0)
                {
                    var candidateMap = drawPsInfo?.TexcoordRenameMap is not null
                        ? new Dictionary<string, string>(drawPsInfo.TexcoordRenameMap, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var hasNonPrimaryVb1 = false;
                    var distinctResolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (Match vm in vb1Matches)
                    {
                        var srcVb1 = vm.Groups[1].Value.Trim();
                        if (srcVb1.Equals("null", StringComparison.OrdinalIgnoreCase)) continue;
                        if (candidateMap.TryGetValue(srcVb1, out var mappedPrimary))
                        {
                            distinctResolved.Add(mappedPrimary);
                            continue;
                        }
                        if (allKnownVb1RenameMap.TryGetValue(srcVb1, out var mappedKnownVb1))
                        {
                            candidateMap[srcVb1] = mappedKnownVb1;
                            distinctResolved.Add(mappedKnownVb1);
                            hasNonPrimaryVb1 = true;
                            continue;
                        }
                        if (emittedAuxVb1Resources.TryGetValue(srcVb1, out var existingAux))
                        {
                            candidateMap[srcVb1] = existingAux;
                            distinctResolved.Add(existingAux);
                            hasNonPrimaryVb1 = true;
                            continue;
                        }
                        if (!allResources.TryGetValue(srcVb1, out var auxRes)
                            || !auxRes.Kv.TryGetValue("filename", out var auxRawFile))
                        {
                            continue;
                        }
                        var isBufferRes = (auxRes.Kv.TryGetValue("type", out var auxType)
                                && (auxType.Equals("Buffer", StringComparison.OrdinalIgnoreCase)
                                    || auxType.Equals("StructuredBuffer", StringComparison.OrdinalIgnoreCase)))
                            || auxRawFile.EndsWith(".buf", StringComparison.OrdinalIgnoreCase);
                        if (!isBufferRes) continue;
                        var auxVfs = vfs.ResolvePath(auxRes.BaseDir, auxRawFile);
                        if (auxVfs is null) continue;

                        var rawStride = auxRes.Kv.TryGetValue("stride", out var stStr) && int.TryParse(stStr, out var st) && st > 0
                            ? st
                            : (drawPsInfo?.PrimaryTexcoordStride ?? 20);
                        var (auxRel, effStride) = CopyOrUpgradeTexcoord(auxVfs, rawStride, part.PartId);
                        var outAuxName = auxRes.OrigName;
                        sb.AppendLine($"[{outAuxName}]");
                        sb.AppendLine("type = Buffer");
                        sb.AppendLine($"stride = {effStride}");
                        sb.AppendLine($"filename = {auxRel}");
                        sb.AppendLine();

                        emittedAuxVb1Resources[srcVb1] = outAuxName;
                        candidateMap[srcVb1] = outAuxName;
                        allKnownVb1RenameMap[srcVb1] = outAuxName;
                        distinctResolved.Add(outAuxName);
                        hasNonPrimaryVb1 = true;
                    }

                    if (hasNonPrimaryVb1 || distinctResolved.Count > 1 || string.IsNullOrEmpty(drawPsInfo?.TexcoordBlock))
                    {
                        drawVb1RenameMap = candidateMap;
                    }
                }
            }

            // Map cross-part borrowed `vb0 = ResourceXVB0` aliases to the producer's persistent SkinnedOut buffer
            // when the consumer draw borrows skinned geometry from other parts (e.g. Cloth/Body shader borrowing Hair/Legs vb0).
            Dictionary<string, string>? drawVb0RenameMap = null;
            Dictionary<string, string>? drawVb2RenameMap = null;
            if (so0MergePlan is null && so0ProducerKeyByAlias.Count > 0)
            {
                var consumerKey = part.PreSkin?.T0PositionHash.ToLowerInvariant();
                foreach (Match vm in Regex.Matches(draw.Body, @"^[ \t]*vb0[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    var alias = vm.Groups[1].Value.Trim();
                    if (so0ProducerKeyByAlias.TryGetValue(alias, out var prod)
                        && !prod.PreSkinKey.Equals(consumerKey, StringComparison.OrdinalIgnoreCase)
                        && emittedPreSkins.TryGetValue(prod.PreSkinKey, out var prodPs))
                    {
                        drawVb0RenameMap ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        drawVb0RenameMap[alias] = prodPs.SkinnedOutRes;
                    }
                }
                if (drawVb0RenameMap is not null)
                {
                    foreach (Match v2m in Regex.Matches(draw.Body, @"^[ \t]*vb2[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    {
                        var srcVb2 = v2m.Groups[1].Value.Trim();
                        if (allKnownVb2RenameMap.TryGetValue(srcVb2, out var dstVb2))
                        {
                            drawVb2RenameMap ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            drawVb2RenameMap[srcVb2] = dstVb2;
                        }
                    }
                }
            }

            sb.AppendLine($"[TextureOverride_{part.PartId}_{range.SubpartName}_{drawIdx}Draw]");
            EmitDrawMatchHeaders(sb, part, range);
            if ((!isPureTextureRangeDraw || range.IndexCount > 0) && !isConditionalGeometryDraw)
            {
                sb.AppendLine("handling = skip");
            }

            // Propagate both part-local VB flags (e.g. $face_on = 1, $hair_on = 1) and global $active flags!
            var emittedFlagVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (vg is not null)
            {
                foreach (var assignment in vg.ActiveFlags)
                {
                    var varName = assignment.Split('=')[0].Trim();
                    if (emittedFlagVars.Add(varName))
                    {
                        sb.AppendLine(assignment);
                    }
                }
            }
            foreach (var flag in analysis.ActiveFlagsToInject)
            {
                if (emittedFlagVars.Add(flag))
                {
                    sb.AppendLine($"{flag} = 1");
                }
            }
            var curDrawHash = GetDrawMatchHash(part);
            if (flagAssignmentsByDrawHash.TryGetValue(curDrawHash, out var inlinedDrawFlags))
            {
                inlinedFlagDrawHashes.Add(curDrawHash);
                foreach (var fl in inlinedDrawFlags)
                {
                    var varName = fl.Split('=')[0].Trim();
                    if (emittedFlagVars.Add(varName))
                    {
                        sb.AppendLine(fl);
                    }
                }
            }

            List<string>? conditionalGeomInjectLines = null;
            if (so0MergePlan is not null)
            {
                foreach (var mergeCs in so0MergePlan.MergeShaderNames)
                {
                    sb.AppendLine($"run = {mergeCs}");
                }
                sb.AppendLine($"vb0 = {so0MergePlan.MergedOutResName}");
                sb.AppendLine($"vb1 = {so0MergePlan.MergedTexcoordResName}");
                sb.AppendLine($"vb2 = {so0MergePlan.MergedBlendResName}");
                sb.AppendLine($"vb3 = {so0MergePlan.MergedOutResName}");
                sb.AppendLine($"ib = {so0MergePlan.MergedIndexResName}");
            }
            else if (!isPureTextureRangeDraw
                     && part.PreSkin is not null
                     && emittedPreSkins.TryGetValue(part.PreSkin.T0PositionHash.ToLowerInvariant(), out var psOut))
            {
                if (isConditionalGeometryDraw)
                {
                    conditionalGeomInjectLines = ["handling = skip"];
                    if (!string.IsNullOrEmpty(psOut.TexcoordBlock)) conditionalGeomInjectLines.Add(psOut.TexcoordBlock);
                    if (!string.IsNullOrEmpty(psOut.BlendBlock)) conditionalGeomInjectLines.Add(psOut.BlendBlock);
                }
                else
                {
                    // Project Bunny v3 automatically redirects vb0 to cs_preskin_output_resource across command lists;
                    // do NOT emit explicit `vb0 = ref *_SkinnedOut` here (breaks multi-command-list overworld rendering).
                    if (!string.IsNullOrEmpty(psOut.TexcoordBlock))
                    {
                        sb.AppendLine(psOut.TexcoordBlock);
                    }
                    if (!string.IsNullOrEmpty(psOut.BlendBlock))
                    {
                        sb.AppendLine(psOut.BlendBlock);
                    }
                }
            }
            else if (isConditionalGeometryDraw)
            {
                conditionalGeomInjectLines = ["handling = skip"];
            }

            if (multiIbMergePlan is not null)
            {
                sb.AppendLine($"ib = {multiIbMergePlan.MergedIndexResName}");
            }
            else if (so0MergePlan is null && !isConditionalGeometryDraw && ibRenameMap.Count == 1 && !Regex.IsMatch(draw.Body, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                sb.AppendLine($"ib = {ibRenameMap.Values.First()}");
            }

            // Emit classic XXMI sibling texture overrides + Blend-section ps-t* overrides BEFORE drawindexed (skipping Outline Pass ps == 2).
            var boundPsSlots = Dx11IniSyntax.CollectBoundPsSlots(draw.Body, part.TextureSlotMap);
            var extraTexLines = new List<string>();
            var extraPbTexLines = new List<string>();
            if (draw.SiblingTextures is { Count: > 0 })
            {
                foreach (var (slotKind, rawTexBody, _) in draw.SiblingTextures)
                {
                    var slotName = Dx11IniSyntax.ResolveTextureSlot(slotKind, part.TextureSlotMap);
                    if (boundPsSlots.Contains(slotName)) continue;
                    var translatedTex = TranslateSiblingTextureBody(
                        rawTexBody,
                        slotKind,
                        part.TextureSlotMap,
                        referencedTextureResources,
                        knownResNames,
                        options.UseSharedCoreFallbackResources);
                    if (!string.IsNullOrWhiteSpace(translatedTex))
                    {
                        boundPsSlots.Add(slotName);
                        var linesToAdd = translatedTex.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                        if (options.UseSharedCoreFallbackResources
                            && translatedTex.Contains(@"Resource\PB\", StringComparison.OrdinalIgnoreCase))
                        {
                            extraPbTexLines.AddRange(linesToAdd);
                        }
                        else
                        {
                            extraTexLines.AddRange(linesToAdd);
                        }
                    }
                }
            }

            if (!draw.IsNullIb && pureTexturesByMatchKey.TryGetValue(curDrawHash, out var partPureTexList))
            {
                var seenInlinedSlots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var seenInlinedTopLines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (pt, _, targetSlot) in partPureTexList)
                {
                    if (!string.IsNullOrWhiteSpace(targetSlot))
                    {
                        if (boundPsSlots.Contains(targetSlot) || !seenInlinedSlots.Add(targetSlot))
                        {
                            continue;
                        }
                    }
                    else
                    {
                        var ptSlots = Dx11IniSyntax.CollectBoundPsSlots(pt.Body, part.TextureSlotMap);
                        if (ptSlots.Count > 0 && ptSlots.All(boundPsSlots.Contains))
                        {
                            continue;
                        }
                    }

                    var translatedPt = TranslatePureTextureBody(
                        pt.Body,
                        part.TextureSlotMap,
                        referencedTextureResources,
                        knownResNames,
                        targetSlot,
                        analysis.StrippedSectionNames,
                        options.UseSharedCoreFallbackResources);
                    if (string.IsNullOrWhiteSpace(translatedPt)) continue;

                    if (!string.IsNullOrWhiteSpace(targetSlot))
                    {
                        boundPsSlots.Add(targetSlot);
                    }
                    else
                    {
                        foreach (var s in Dx11IniSyntax.CollectBoundPsSlots(pt.Body, part.TextureSlotMap))
                        {
                            boundPsSlots.Add(s);
                        }
                    }

                    var ptDepth = 0;
                    var filteredPtLines = new List<string>();
                    foreach (var ptLine in translatedPt.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        var ptTrim = ptLine.Trim();
                        if (Regex.IsMatch(ptTrim, @"^if\b", RegexOptions.IgnoreCase))
                        {
                            ptDepth++;
                            filteredPtLines.Add(ptLine);
                            continue;
                        }
                        if (Regex.IsMatch(ptTrim, @"^endif\b", RegexOptions.IgnoreCase))
                        {
                            ptDepth = Math.Max(0, ptDepth - 1);
                            filteredPtLines.Add(ptLine);
                            continue;
                        }
                        if (ptDepth == 0 && Regex.IsMatch(ptTrim, @"^(?:ps-t\d+|Resource\\PB\\(?:Diffuse|NormalMap|LightMap|MaterialMap|GlowMap))\s*=", RegexOptions.IgnoreCase))
                        {
                            var normPt = Regex.Replace(ptTrim, @"\s+", " ");
                            if (!seenInlinedTopLines.Add(normPt))
                            {
                                continue;
                            }
                        }
                        filteredPtLines.Add(ptLine);
                    }

                    if (filteredPtLines.Count == 0) continue;
                    if (options.UseSharedCoreFallbackResources
                        && filteredPtLines.Any(l => l.Contains(@"Resource\PB\", StringComparison.OrdinalIgnoreCase)))
                    {
                        extraPbTexLines.AddRange(filteredPtLines);
                    }
                    else
                    {
                        extraTexLines.AddRange(filteredPtLines);
                    }
                }
            }

            if (vg?.ExtraTextureBindings is { Count: > 0 })
            {
                foreach (var (slotNum, resName) in vg.ExtraTextureBindings)
                {
                    var slotName = $"ps-t{slotNum}";
                    if (boundPsSlots.Contains(slotName)) continue;
                    if (resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && !knownResNames.Contains(resName)) continue;
                    referencedTextureResources.Add(resName);
                    boundPsSlots.Add(slotName);
                    if (options.UseSharedCoreFallbackResources
                        && TryMapPsSlotNumToPbResource(slotNum, out var pbSlotRes))
                    {
                        extraPbTexLines.Add($"{pbSlotRes} = ref {resName}");
                    }
                    else
                    {
                        extraTexLines.Add($"{slotName} = {resName}");
                    }
                }
            }

            // ZZMI SlotFix parity: when a 3D mesh draw replaces Diffuse (ps-t3) without supplying a NormalMap (ps-t4),
            // bind a neutral FlatNormalMap on ps-t4 so vanilla shorts/lace/seam normal bumps never bleed through.
            // (In shared-core dynamic slot mode, CommandList\PB\SetTextures handles body FlatNormalMap automatically at runtime via ps-t4->format == 28.)
            var flatNormalResName = options.UseSharedCoreFallbackResources
                ? Dx12ModService.SharedFlatNormalResourceName
                : "Resource_PB_FlatNormalMap";
            var emptyGlowResName = options.UseSharedCoreFallbackResources
                ? Dx12ModService.SharedEmptyGlowResourceName
                : "Resource_PB_EmptyGlowMap";
            if (!isPureTextureRangeDraw
                && !draw.IsNullIb
                && !part.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase))
            {
                if (!options.UseSharedCoreFallbackResources)
                {
                    var hasDiffuse = boundPsSlots.Contains("ps-t3")
                        || HasTransitivePsSlotBinding(draw.Body, "ps-t3", callableBodiesForDraws, part.TextureSlotMap);
                    var hasNormal = boundPsSlots.Contains("ps-t4")
                        || HasTransitivePsSlotBinding(draw.Body, "ps-t4", callableBodiesForDraws, part.TextureSlotMap);
                    if (hasDiffuse && !hasNormal)
                    {
                        needsFlatNormalMap = true;
                        boundPsSlots.Add("ps-t4");
                        extraTexLines.Add($"ps-t4 = {flatNormalResName}");
                    }
                }

                // ZZMI SlotFix Glow.Disable parity: when a draw explicitly requests disabling glow via
                // EmptyGlowMap (GlowGradient/WengineFx) or `$is_disable_glow = 1` without binding ps-t7,
                // bind an all-black EmptyGlowMap on ps-t7 so vanilla emissive glow does not bleed through.
                var requestsDisableGlow = Regex.IsMatch(
                    draw.Body,
                    @"(?:is_disable_glow[ \t]*=[ \t]*1\b|Resource\\ZZMI\\(?:GlowGradient|WengineFx\d*)[ \t]*=[ \t]*(?:ref[ \t]+|copy[ \t]+)?Resource\\ZZMI\\EmptyGlowMap\b)",
                    RegexOptions.IgnoreCase);
                if (requestsDisableGlow
                    && !boundPsSlots.Contains("ps-t7")
                    && !HasTransitivePsSlotBinding(draw.Body, "ps-t7", callableBodiesForDraws, part.TextureSlotMap))
                {
                    needsEmptyGlowMap = true;
                    boundPsSlots.Add("ps-t7");
                    if (options.UseSharedCoreFallbackResources)
                    {
                        extraPbTexLines.Add($"{Dx12ModService.SharedGlowMapResourceName} = ref {emptyGlowResName}");
                    }
                    else
                    {
                        extraTexLines.Add($"ps-t7 = {emptyGlowResName}");
                    }
                }
            }

            if (extraTexLines.Count > 0)
            {
                sb.AppendLine("if ps != 2");
                foreach (var tl in extraTexLines)
                {
                    sb.AppendLine($"    {tl}");
                }
                sb.AppendLine("endif");
            }

            var sectionUsesRabbitFx = BodyUsesRabbitFxTransitively(draw.Body);
            var isFaceDrawWithOutline = hasFaceOutlineFilter && part.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase);
            var appendDrawAutoAfterConditionalIb = isConditionalGeometryDraw
                && !Dx11IniSyntax.HasTransitiveDrawCall(draw.Body, callableBodiesForDraws);
            var translatedBody = TranslateDrawBody(
                draw.Body,
                part.TextureSlotMap,
                so0MergePlan is null && multiIbMergePlan is null ? drawRemap : null,
                referencedTextureResources,
                so0MergePlan is null && multiIbMergePlan is null ? ibRenameMap : null,
                knownResNames,
                is3dDrawSection: true,
                lineDrawRemap: so0MergePlan?.LineDrawRemap ?? multiIbMergePlan?.LineDrawRemap,
                strippedSections: analysis.StrippedSectionNames,
                copyBlockedResources: nonFileCopyBlockedResources,
                conditionalIbPrependLines: conditionalGeomInjectLines,
                useFaceOutlineRouting: isFaceDrawWithOutline,
                referencedCustomShaders: referencedBlendCustomShaders,
                appendDrawAutoAfterConditionalIb: appendDrawAutoAfterConditionalIb,
                useSharedCoreFallbackResources: options.UseSharedCoreFallbackResources,
                enableRabbitFxRouting: sectionUsesRabbitFx,
                pbSlotSettingCmdLists: pbSlotSettingCmdLists,
                drawingCmdLists: drawingCmdLists,
                initialHasPendingPbSlots: extraPbTexLines.Count > 0,
                vb1RenameMap: drawVb1RenameMap,
                vb0RenameMap: drawVb0RenameMap,
                vb2RenameMap: drawVb2RenameMap,
                isTopLevelDrawOverride: true,
                ttlDrawingHelpers: ttlDrawingHelpers,
                ttlNeedsCallerMaskHelpers: ttlNeedsCallerMaskHelpers,
                preservedCbPatchResources: preservedCbPatchResources);
            translatedBody = Dx11IniSyntax.SanitizeUnbalancedControlFlow(translatedBody);

            if (extraPbTexLines.Count > 0)
            {
                foreach (var tl in extraPbTexLines)
                {
                    sb.AppendLine(tl);
                }
                if (string.IsNullOrWhiteSpace(translatedBody))
                {
                    sb.AppendLine($"run = {Dx12ModService.SharedSetTexturesCommandListName}");
                }
            }

            if (!string.IsNullOrWhiteSpace(translatedBody))
            {
                sb.AppendLine(translatedBody);
            }
            // If DX11 relied on an outer [TextureOverride*IB] `drawindexed = auto` wrapper (no drawindexed in this section or its called CommandLists/CustomShaders),
            // emit `drawindexed = auto` so `handling = skip` draws the replacement IB instead of making the mesh invisible!
            var hasExplicitDraw = Dx11IniSyntax.HasTransitiveDrawCall(translatedBody, callableBodiesForDraws);
            if (!hasExplicitDraw && isPureTextureRangeDraw && range.IndexCount > 0)
            {
                if (sectionUsesRabbitFx)
                {
                    sb.AppendLine($"{Dx12ModService.SharedRfxCountVarName} = {range.IndexCount}");
                    sb.AppendLine($"{Dx12ModService.SharedRfxStartVarName} = {range.FirstIndex}");
                    sb.AppendLine($"run = {Dx12ModService.SharedRfxDrawCommandListName}");
                }
                else
                {
                    sb.AppendLine($"drawindexed = {range.IndexCount}, {range.FirstIndex}, 0");
                }
            }
            else if (!hasExplicitDraw && !isPureTextureRangeDraw && !isConditionalGeometryDraw && (distinctIbResources.Count > 0 || so0MergePlan is not null))
            {
                if (sectionUsesRabbitFx)
                {
                    sb.AppendLine($"{Dx12ModService.SharedRfxAutoVarName} = 1");
                    sb.AppendLine($"run = {Dx12ModService.SharedRfxDrawCommandListName}");
                }
                else
                {
                    sb.AppendLine("drawindexed = auto");
                }
            }

            var anyRfxInSection = sectionUsesRabbitFx;
            foreach (var (bDraw, bProdPart, prodPs, bIbRenameMap, bDrawRemap) in preparedBorrowedDraws)
            {
                var bUsesRabbitFx = sectionUsesRabbitFx || BodyUsesRabbitFxTransitively(bDraw.Body);
                if (bUsesRabbitFx) anyRfxInSection = true;
                sb.AppendLine($"vb0 = {prodPs.SkinnedOutRes}");
                if (!string.IsNullOrEmpty(prodPs.TexcoordBlock))
                {
                    sb.AppendLine(prodPs.TexcoordBlock);
                }
                if (!string.IsNullOrEmpty(prodPs.BlendBlock))
                {
                    sb.AppendLine(prodPs.BlendBlock);
                }
                // Bind vb3 (ZZZ previous-frame skinned position slot for TAA/MotionVector pass) to the
                // producer's SkinnedOut buffer too; otherwise vb3 stays bound to the consumer part's
                // previous-frame VB and produces bogus cross-part velocity vectors (severe overworld/combat smear).
                sb.AppendLine($"vb3 = {prodPs.SkinnedOutRes}");
                if (bIbRenameMap.Count == 1 && !Regex.IsMatch(bDraw.Body, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    sb.AppendLine($"ib = {bIbRenameMap.Values.First()}");
                }
                var bTranslated = TranslateDrawBody(
                    bDraw.Body,
                    part.TextureSlotMap,
                    bDrawRemap,
                    referencedTextureResources,
                    bIbRenameMap,
                    knownResNames,
                    is3dDrawSection: true,
                    strippedSections: analysis.StrippedSectionNames,
                    copyBlockedResources: nonFileCopyBlockedResources,
                    useFaceOutlineRouting: isFaceDrawWithOutline,
                    referencedCustomShaders: referencedBlendCustomShaders,
                    useSharedCoreFallbackResources: options.UseSharedCoreFallbackResources,
                    enableRabbitFxRouting: bUsesRabbitFx,
                    pbSlotSettingCmdLists: pbSlotSettingCmdLists,
                    drawingCmdLists: drawingCmdLists,
                    ttlDrawingHelpers: ttlDrawingHelpers,
                    ttlNeedsCallerMaskHelpers: ttlNeedsCallerMaskHelpers,
                preservedCbPatchResources: preservedCbPatchResources);
                bTranslated = Dx11IniSyntax.SanitizeUnbalancedControlFlow(bTranslated);
                if (!string.IsNullOrWhiteSpace(bTranslated))
                {
                    sb.AppendLine(bTranslated);
                }
                if (!Dx11IniSyntax.HasTransitiveDrawCall(bTranslated, callableBodiesForDraws) && bIbRenameMap.Count > 0)
                {
                    if (bUsesRabbitFx)
                    {
                        sb.AppendLine($"{Dx12ModService.SharedRfxAutoVarName} = 1");
                        sb.AppendLine($"run = {Dx12ModService.SharedRfxDrawCommandListName}");
                    }
                    else
                    {
                        sb.AppendLine("drawindexed = auto");
                    }
                }
            }
            if (anyRfxInSection)
            {
                sb.AppendLine($"run = {Dx12ModService.SharedRfxResetCommandListName}");
            }
            sb.AppendLine();
        }

        if (sb.Length > drawSectionsStartPos)
        {
            var emittedDrawsText = sb.ToString(drawSectionsStartPos, sb.Length - drawSectionsStartPos);
            var fixedDrawsText = emittedDrawsText;
            if (!skipCrossPartAndSo0AstPasses && strippedUnmergedSo0Conditions.Count > 0)
            {
                fixedDrawsText = UnwrapMirroredSo0SkipGuards(fixedDrawsText, strippedUnmergedSo0Conditions);
            }
            fixedDrawsText = RewriteDx11DrawConditionPredicates(fixedDrawsText);
            if (!string.Equals(fixedDrawsText, emittedDrawsText, StringComparison.Ordinal))
            {
                sb.Remove(drawSectionsStartPos, sb.Length - drawSectionsStartPos);
                sb.Append(fixedDrawsText);
            }
        }

        // Emit matched pure texture overrides (e.g., Face / EyeBrows makeup or pure-texture Body/Hair/Legs recolor mods) and standalone skip-only overrides.
        var emittedDrawRangeKeys = analysis.MatchedDraws
            .Select(m => $"{GetDrawMatchHash(m.Part).ToLowerInvariant()}:{m.Range.FirstIndex}:{m.Range.IndexCount}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var knownPureResNames = validResNames;
        var ptIdx = 0;

        // First emit standalone skip-only overrides.
        foreach (var (pt, part, _) in analysis.MatchedPureTextures.Where(x => x.Override.IsSkipOnly))
        {
            ptIdx++;
            var skipBody = BuildCleanSkipBody(pt.Body, analysis.StrippedSectionNames);
            var drawHash = GetDrawMatchHash(part);
            var skipRanges = part.Ranges
                .Where(r => r.IndexCount > 0 && !emittedDrawRangeKeys.Contains($"{drawHash.ToLowerInvariant()}:{r.FirstIndex}:{r.IndexCount}"))
                .ToList();

            if (skipRanges.Count > 0)
            {
                for (var rIdx = 0; rIdx < skipRanges.Count; rIdx++)
                {
                    var rng = skipRanges[rIdx];
                    emittedDrawRangeKeys.Add($"{drawHash.ToLowerInvariant()}:{rng.FirstIndex}:{rng.IndexCount}");
                    var rangeSuffix = skipRanges.Count == 1 ? string.Empty : $"_r{rIdx}";
                    sb.AppendLine($"[TextureOverride_{part.PartId}_Skip_{ptIdx}{rangeSuffix}]");
                    EmitDrawMatchHeaders(sb, part, rng);
                    sb.AppendLine(skipBody);
                    sb.AppendLine();
                }
            }
            else if (!part.Ranges.Any(r => r.IndexCount > 0))
            {
                sb.AppendLine($"[TextureOverride_{part.PartId}_Skip_{ptIdx}]");
                EmitDrawMatchHeaders(sb, part);
                sb.AppendLine(skipBody);
                sb.AppendLine();
            }
        }

        // Auto-skip any uncovered game subpart (including sibling Parts sharing the same PreSkin t0PositionHash)
        // whose PreSkin vertex buffer was replaced by a custom mod mesh. Otherwise the game draws original IB
        // triangles against the mod's incompatible SkinnedOut vertex buffer, causing severe vertex explosion.
        // Never emit unguarded UncoveredSkip for Unity's shared global post-process quad IB (e.g. a354e7dd,
        // firstIndex=0, indexCount=6) or tiny 6-index sibling quads, which would freeze the game's Bloom pipeline.
        var coveredDrawHashes = new HashSet<string>(
            emittedDrawRangeKeys.Select(k => k.Split(':')[0]),
            StringComparer.OrdinalIgnoreCase);

        foreach (var skinPart in skin.Parts)
        {
            if (skinPart.PreSkin is null || string.IsNullOrWhiteSpace(skinPart.PreSkin.T0PositionHash))
            {
                continue;
            }
            if (!emittedPreSkins.TryGetValue(skinPart.PreSkin.T0PositionHash.ToLowerInvariant(), out var uncoveredPreSkin))
            {
                continue;
            }
            if (CharacterProfileService.IsSharedPostProcessQuadPart(skinPart))
            {
                continue;
            }
            var drawHash = GetDrawMatchHash(skinPart);
            if (string.IsNullOrWhiteSpace(drawHash)
                || CharacterProfileService.IsSharedPostProcessQuadIbHash(skinPart.Dx12IbHash))
            {
                continue;
            }
            var isSiblingUnmatchedIb = !coveredDrawHashes.Contains(drawHash);
            var preservesVanillaSubparts = !isSiblingUnmatchedIb
                && PartPreservesVanillaUncoveredSubparts(
                    drawHash,
                    GetDrawMatchHash,
                    analysis,
                    callableBodiesForDraws,
                    allResources,
                    vfs);
            foreach (var rng in skinPart.Ranges)
            {
                if (rng.IndexCount <= 0) continue;
                if (isSiblingUnmatchedIb && rng.FirstIndex == 0 && rng.IndexCount <= 6)
                {
                    continue;
                }
                var rangeKey = $"{drawHash.ToLowerInvariant()}:{rng.FirstIndex}:{rng.IndexCount}";
                if (!emittedDrawRangeKeys.Add(rangeKey)) continue;
                var safeSub = Regex.Replace(rng.SubpartName ?? $"R{rng.FirstIndex}", @"[^A-Za-z0-9_]", "_");
                if (preservesVanillaSubparts)
                {
                    // Append-only / vanilla-preserving mesh on this IB without an IB-wide `handling = skip` wrapper
                    // (e.g. custom hair IB indexing vertices >= 10000 while leaving vanilla bangs at first_index = 33363 un-skipped):
                    // bind the part's PreSkin Texcoord + Blend VBs without `handling = skip` so the vanilla subpart renders natively!
                    sb.AppendLine($"[TextureOverride_{skinPart.PartId}_{safeSub}_VanillaSubpart]");
                    EmitDrawMatchHeaders(sb, skinPart, rng);
                    foreach (var flag in analysis.ActiveFlagsToInject)
                    {
                        sb.AppendLine($"{flag} = 1");
                    }
                    if (!string.IsNullOrEmpty(uncoveredPreSkin.TexcoordBlock))
                    {
                        sb.AppendLine(uncoveredPreSkin.TexcoordBlock);
                    }
                    if (!string.IsNullOrEmpty(uncoveredPreSkin.BlendBlock))
                    {
                        sb.AppendLine(uncoveredPreSkin.BlendBlock);
                    }
                    sb.AppendLine();
                }
                else
                {
                    sb.AppendLine($"[TextureOverride_{skinPart.PartId}_{safeSub}_UncoveredSkip]");
                    EmitDrawMatchHeaders(sb, skinPart, rng);
                    sb.AppendLine("handling = skip");
                    sb.AppendLine();
                }
            }
        }

        // Group non-skip pure-texture overrides by target part draw match hash so multi-slot recolor mods
        // (e.g. separate Diffuse + NormalMap + LightMap + MaterialMap `this =` overrides for Body) combine cleanly
        // into a single `[TextureOverride_{Part}_{Range}_{idx}PureTex]` per draw range instead of colliding!
        foreach (var partGroup in analysis.MatchedPureTextures
                     .Where(x => !x.Override.IsSkipOnly && !x.Override.IsFlagOnly)
                     .GroupBy(x => GetDrawMatchHash(x.Part), StringComparer.OrdinalIgnoreCase))
        {
            ptIdx++;
            var part = partGroup.First().Part;
            var seenSlotBindings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenTopLevelSlotLines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var combinedLines = new List<string>();
            foreach (var (pt, _, targetSlot) in partGroup)
            {
                var translated = TranslatePureTextureBody(
                    pt.Body,
                    part.TextureSlotMap,
                    referencedTextureResources,
                    knownPureResNames,
                    targetSlot,
                    analysis.StrippedSectionNames,
                    options.UseSharedCoreFallbackResources);
                if (string.IsNullOrWhiteSpace(translated)) continue;
                var slotKey = targetSlot ?? $"raw:{pt.SectionName}";
                // Deduplicate identical slot overrides (e.g. 1024 + 2048 Diffuse aliases for the same texture).
                if (!string.IsNullOrWhiteSpace(targetSlot) && !seenSlotBindings.Add(slotKey))
                {
                    continue;
                }
                var depth = 0;
                foreach (var line in translated.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var t = line.Trim();
                    if (Regex.IsMatch(t, @"^if\b", RegexOptions.IgnoreCase))
                    {
                        depth++;
                        combinedLines.Add(line);
                        continue;
                    }
                    if (Regex.IsMatch(t, @"^endif\b", RegexOptions.IgnoreCase))
                    {
                        depth = Math.Max(0, depth - 1);
                        combinedLines.Add(line);
                        continue;
                    }
                    if (depth == 0 && Regex.IsMatch(t, @"^(?:ps-t\d+|Resource\\PB\\(?:Diffuse|NormalMap|LightMap|MaterialMap|GlowMap))\s*=", RegexOptions.IgnoreCase))
                    {
                        var normalizedLine = Regex.Replace(t, @"\s+", " ");
                        if (!seenTopLevelSlotLines.Add(normalizedLine))
                        {
                            continue;
                        }
                    }
                    combinedLines.Add(line);
                }
            }
            if (combinedLines.Count == 0) continue;

            var combinedTranslated = string.Join(Environment.NewLine, combinedLines);
            var isFacePart = part.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase);

            void EmitPureTextureLines(StringBuilder dst)
            {
                if (options.UseSharedCoreFallbackResources
                    && combinedTranslated.Contains(@"Resource\PB\", StringComparison.OrdinalIgnoreCase))
                {
                    dst.AppendLine(combinedTranslated);
                    dst.AppendLine($"run = {Dx12ModService.SharedSetTexturesCommandListName}");
                }
                else if (isFacePart && skin.ShaderFilters is { Count: > 0 })
                {
                    dst.AppendLine("if ps == 3");
                    foreach (var line in combinedLines)
                    {
                        dst.AppendLine("    " + line);
                    }
                    if (hasFaceOutlineFilter)
                    {
                        var outlineTranslated = Regex.Replace(combinedTranslated, @"\bps-t3\b", "ps-t2", RegexOptions.IgnoreCase);
                        dst.AppendLine("elif ps == 4");
                        foreach (var line in outlineTranslated.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                        {
                            dst.AppendLine("    " + line);
                        }
                    }
                    dst.AppendLine("endif");
                }
                else if (skin.ShaderFilters is { Count: > 0 })
                {
                    dst.AppendLine("if ps != 2");
                    foreach (var line in combinedLines)
                    {
                        dst.AppendLine("    " + line);
                    }
                    dst.AppendLine("endif");
                }
                else
                {
                    dst.AppendLine(combinedTranslated);
                }
            }

            var drawHash = GetDrawMatchHash(part);
            var availableRanges = part.Ranges
                .Where(r => r.IndexCount > 0 && !emittedDrawRangeKeys.Contains($"{drawHash.ToLowerInvariant()}:{r.FirstIndex}:{r.IndexCount}"))
                .ToList();

            var hasConditionalSkip = Regex.IsMatch(
                combinedTranslated,
                @"^[ \t]*handling[ \t]*=[ \t]*skip\b",
                RegexOptions.Multiline | RegexOptions.IgnoreCase);

            if (availableRanges.Count > 0)
            {
                foreach (var rng in availableRanges)
                {
                    emittedDrawRangeKeys.Add($"{drawHash.ToLowerInvariant()}:{rng.FirstIndex}:{rng.IndexCount}");
                    sb.AppendLine($"[TextureOverride_{part.PartId}_{rng.SubpartName}_{ptIdx}PureTex]");
                    EmitDrawMatchHeaders(sb, part, rng);
                    if (!hasConditionalSkip)
                    {
                        sb.AppendLine("handling = skip");
                    }
                    foreach (var flag in analysis.ActiveFlagsToInject)
                    {
                        sb.AppendLine($"{flag} = 1");
                    }
                    if (flagAssignmentsByDrawHash.TryGetValue(drawHash, out var pureTexExtraFlags))
                    {
                        inlinedFlagDrawHashes.Add(drawHash);
                        foreach (var fl in pureTexExtraFlags)
                        {
                            sb.AppendLine(fl);
                        }
                    }
                    EmitPureTextureLines(sb);
                    if (!hasConditionalSkip)
                    {
                        sb.AppendLine($"drawindexed = {rng.IndexCount}, {rng.FirstIndex}, 0");
                    }
                    sb.AppendLine();
                }
            }
            else if (!part.Ranges.Any(r => r.IndexCount > 0))
            {
                sb.AppendLine($"[TextureOverride_{part.PartId}_{ptIdx}]");
                EmitDrawMatchHeaders(sb, part);
                if (flagAssignmentsByDrawHash.TryGetValue(drawHash, out var fallbackExtraFlags))
                {
                    inlinedFlagDrawHashes.Add(drawHash);
                    foreach (var fl in fallbackExtraFlags)
                    {
                        sb.AppendLine(fl);
                    }
                }
                EmitPureTextureLines(sb);
                sb.AppendLine();
            }
        }

        // Emit standalone flag-only passthrough triggers only for draw hashes not already covered by a Draw/PureTex section
        // (range-specific Draw sections with `handling = skip` would otherwise shadow a hash-only `[TextureOverride_*_Flag_*]`).
        foreach (var flagGroup in analysis.MatchedPureTextures
                     .Where(x => x.Override.IsFlagOnly)
                     .GroupBy(x => GetDrawMatchHash(x.Part), StringComparer.OrdinalIgnoreCase))
        {
            var firstItem = flagGroup.First();
            var drawHash = GetDrawMatchHash(firstItem.Part);
            if (inlinedFlagDrawHashes.Contains(drawHash)) continue;
            if (!flagAssignmentsByDrawHash.TryGetValue(drawHash, out var uniqueFlags) || uniqueFlags.Count == 0) continue;

            var flagRanges = firstItem.Part.Ranges.Where(r => r.IndexCount > 0).ToList();
            if (flagRanges.Count > 0)
            {
                for (var rIdx = 0; rIdx < flagRanges.Count; rIdx++)
                {
                    ptIdx++;
                    var rng = flagRanges[rIdx];
                    var rangeSuffix = flagRanges.Count == 1 ? string.Empty : $"_r{rIdx}";
                    sb.AppendLine($"[TextureOverride_{firstItem.Part.PartId}_Flag_{ptIdx}{rangeSuffix}]");
                    EmitDrawMatchHeaders(sb, firstItem.Part, rng);
                    foreach (var fl in uniqueFlags)
                    {
                        sb.AppendLine(fl);
                    }
                    sb.AppendLine();
                }
            }
            else
            {
                ptIdx++;
                sb.AppendLine($"[TextureOverride_{firstItem.Part.PartId}_Flag_{ptIdx}]");
                EmitDrawMatchHeaders(sb, firstItem.Part);
                foreach (var fl in uniqueFlags)
                {
                    sb.AppendLine(fl);
                }
                sb.AppendLine();
            }
        }

        // Compute transitive reachability of CommandLists and non-HLSL blend CustomShaders from all emitted entry points
        // (Present, Key*, TextureOverride*, UI overlays, compute shaders) so chained CustomShaders (e.g. CustomShaderSocks1 ->
        // CustomShaderSocks2 -> CustomShaderSocks3) are fully preserved while dead uncalled leftover CommandLists are pruned.
        var commandListBodiesByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, cn, cb) in allCommandLists)
        {
            if (!commandListBodiesByName.ContainsKey(cn))
            {
                commandListBodiesByName[cn] = cb;
            }
        }

        var reachableCommandLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var callableQueue = new Queue<string>();
        var runDirectiveRx = new Regex(@"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);

        void EnqueueCallableTarget(string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return;
            if (commandListBodiesByName.ContainsKey(target))
            {
                if (reachableCommandLists.Add(target))
                {
                    callableQueue.Enqueue(target);
                }
                return;
            }
            if (customShaderBodiesByName.ContainsKey(target))
            {
                if (referencedBlendCustomShaders.Add(target))
                {
                    callableQueue.Enqueue(target);
                }
                return;
            }
            // Handle cross-namespace local calls like `CommandList\Ns\Foo` when local section is `CommandListFoo`.
            if (target.StartsWith(@"CommandList\", StringComparison.OrdinalIgnoreCase))
            {
                var lastSlash = target.LastIndexOf('\\');
                if (lastSlash >= 0 && lastSlash + 1 < target.Length)
                {
                    var shortName = "CommandList" + target[(lastSlash + 1)..];
                    if (commandListBodiesByName.ContainsKey(shortName) && reachableCommandLists.Add(shortName))
                    {
                        callableQueue.Enqueue(shortName);
                    }
                }
            }
        }

        foreach (Match rm in runDirectiveRx.Matches(sb.ToString()))
        {
            EnqueueCallableTarget(rm.Groups[1].Value.Trim());
        }
        foreach (var (_, _, uiBody) in allUiOverlayShaders)
        {
            foreach (Match rm in runDirectiveRx.Matches(uiBody))
            {
                EnqueueCallableTarget(rm.Groups[1].Value.Trim());
            }
        }
        if (analysis.TextureComputeShaders is { Count: > 0 })
        {
            foreach (var texCs in analysis.TextureComputeShaders.Values)
            {
                foreach (Match rm in runDirectiveRx.Matches(texCs.Body))
                {
                    EnqueueCallableTarget(rm.Groups[1].Value.Trim());
                }
            }
        }
        foreach (var cs in referencedBlendCustomShaders.ToList())
        {
            callableQueue.Enqueue(cs);
        }

        while (callableQueue.Count > 0)
        {
            var curName = callableQueue.Dequeue();
            if (!commandListBodiesByName.TryGetValue(curName, out var curBody)
                && !customShaderBodiesByName.TryGetValue(curName, out curBody))
            {
                continue;
            }
            foreach (Match rm in runDirectiveRx.Matches(curBody))
            {
                EnqueueCallableTarget(rm.Groups[1].Value.Trim());
            }
        }

        // Emit preserved reachable CommandLists, 2D UI Overlay CustomShaderElements, 2D RWTexture2D Compute CustomShaders, and referenced non-HLSL blend CustomShaders.
        foreach (var (_, cmdName, cmdBody) in allCommandLists)
        {
            if (cmdName.Contains("ZZMI", StringComparison.OrdinalIgnoreCase)) continue;
            if (!reachableCommandLists.Contains(cmdName)) continue;
            var useFaceRoutingInCmd = hasFaceOutlineFilter && faceCalledCmdLists.Contains(cmdName);
            var useRfxRoutingInCmd = modUsesRabbitFx && draw3dReachableCmdLists.Contains(cmdName);
            Dictionary<string, string>? cmdVb1RenameMap = null;
            var cmdVb1Matches = Regex.Matches(cmdBody, @"^[ \t]*vb1[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (cmdVb1Matches.Count > 0)
            {
                var cmdMap = new Dictionary<string, string>(allKnownVb1RenameMap, StringComparer.OrdinalIgnoreCase);
                var hasValidCmdVb1 = false;
                foreach (Match cvm in cmdVb1Matches)
                {
                    var srcVb1 = cvm.Groups[1].Value.Trim();
                    if (srcVb1.Equals("null", StringComparison.OrdinalIgnoreCase)) continue;
                    if (cmdMap.ContainsKey(srcVb1))
                    {
                        hasValidCmdVb1 = true;
                        continue;
                    }
                    if (!allResources.TryGetValue(srcVb1, out var auxRes)
                        || !auxRes.Kv.TryGetValue("filename", out var auxRawFile))
                    {
                        continue;
                    }
                    var isBufferRes = (auxRes.Kv.TryGetValue("type", out var auxType)
                            && (auxType.Equals("Buffer", StringComparison.OrdinalIgnoreCase)
                                || auxType.Equals("StructuredBuffer", StringComparison.OrdinalIgnoreCase)))
                        || auxRawFile.EndsWith(".buf", StringComparison.OrdinalIgnoreCase);
                    if (!isBufferRes) continue;
                    var auxVfs = vfs.ResolvePath(auxRes.BaseDir, auxRawFile);
                    if (auxVfs is null) continue;
                    var rawStride = auxRes.Kv.TryGetValue("stride", out var stStr) && int.TryParse(stStr, out var st) && st > 0 ? st : 20;
                    var (auxRel, effStride) = CopyOrUpgradeTexcoord(auxVfs, rawStride, useFaceRoutingInCmd ? "Face" : string.Empty);
                    var outAuxName = auxRes.OrigName;
                    sb.AppendLine($"[{outAuxName}]");
                    sb.AppendLine("type = Buffer");
                    sb.AppendLine($"stride = {effStride}");
                    sb.AppendLine($"filename = {auxRel}");
                    sb.AppendLine();
                    emittedAuxVb1Resources[srcVb1] = outAuxName;
                    cmdMap[srcVb1] = outAuxName;
                    allKnownVb1RenameMap[srcVb1] = outAuxName;
                    hasValidCmdVb1 = true;
                }
                if (hasValidCmdVb1)
                {
                    cmdVb1RenameMap = cmdMap;
                }
            }
            Dictionary<string, string>? cmdIbRenameMap = null;
            var cmdIbMatches = Regex.Matches(cmdBody, @"^[ \t]*ib[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (cmdIbMatches.Count > 0)
            {
                var ibMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match cim in cmdIbMatches)
                {
                    var srcIb = cim.Groups[1].Value.Trim();
                    if (srcIb.Equals("null", StringComparison.OrdinalIgnoreCase)) continue;
                    if (emittedAuxIbResources.TryGetValue(srcIb, out var existingAuxIb))
                    {
                        ibMap[srcIb] = existingAuxIb;
                        continue;
                    }
                    if (!allResources.TryGetValue(srcIb, out var auxIbRes)
                        || !auxIbRes.Kv.TryGetValue("filename", out var auxIbRawFile))
                    {
                        continue;
                    }
                    var auxIbFormat = auxIbRes.Kv.TryGetValue("format", out var rawFmt) ? rawFmt.Trim() : string.Empty;
                    var isIbRes = auxIbFormat.Contains("R32_UINT", StringComparison.OrdinalIgnoreCase)
                        || auxIbFormat.Contains("R16_UINT", StringComparison.OrdinalIgnoreCase)
                        || auxIbRawFile.EndsWith(".ib", StringComparison.OrdinalIgnoreCase)
                        || (auxIbRes.Kv.TryGetValue("type", out var auxIbType)
                            && auxIbType.Equals("Buffer", StringComparison.OrdinalIgnoreCase)
                            && auxIbRawFile.EndsWith(".buf", StringComparison.OrdinalIgnoreCase));
                    if (!isIbRes) continue;
                    var auxIbVfs = vfs.ResolvePath(auxIbRes.BaseDir, auxIbRawFile);
                    if (auxIbVfs is null) continue;
                    var auxIbRel = CopyAsset(auxIbVfs, "PortMeshes", meshesDir);
                    var normIbFmt = auxIbFormat.Contains("R16_UINT", StringComparison.OrdinalIgnoreCase)
                        ? "DXGI_FORMAT_R16_UINT"
                        : "DXGI_FORMAT_R32_UINT";
                    var outAuxIbName = auxIbRes.OrigName;
                    sb.AppendLine($"[{outAuxIbName}]");
                    sb.AppendLine("type = Buffer");
                    sb.AppendLine($"format = {normIbFmt}");
                    sb.AppendLine($"filename = {auxIbRel}");
                    sb.AppendLine();
                    emittedAuxIbResources[srcIb] = outAuxIbName;
                    ibMap[srcIb] = outAuxIbName;
                }
                if (ibMap.Count > 0)
                {
                    cmdIbRenameMap = ibMap;
                }
            }
            var rewritten = TranslateDrawBody(
                cmdBody,
                null,
                null,
                referencedTextureResources,
                ibRenameMap: cmdIbRenameMap,
                knownResourceNames: knownResNames,
                is3dDrawSection: useFaceRoutingInCmd || useRfxRoutingInCmd,
                strippedSections: analysis.StrippedSectionNames,
                copyBlockedResources: nonFileCopyBlockedResources,
                useFaceOutlineRouting: useFaceRoutingInCmd,
                referencedCustomShaders: referencedBlendCustomShaders,
                uiSavedSlotResources: uiSavedSlotResources,
                useSharedCoreFallbackResources: options.UseSharedCoreFallbackResources,
                enableRabbitFxRouting: useRfxRoutingInCmd,
                pbSlotSettingCmdLists: pbSlotSettingCmdLists,
                drawingCmdLists: drawingCmdLists,
                vb1RenameMap: cmdVb1RenameMap,
                ttlDrawingHelpers: ttlDrawingHelpers,
                ttlNeedsCallerMaskHelpers: ttlNeedsCallerMaskHelpers,
                preservedCbPatchResources: preservedCbPatchResources);
            sb.AppendLine($"[{cmdName}]");
            sb.AppendLine(rewritten);
            sb.AppendLine();
        }

        var emittedCustomHlslByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string EmitNormalizedHlsl(string vfsPath, string prefix, bool isComputeShader)
        {
            var cacheKey = $"{prefix}:{vfsPath}";
            if (emittedCustomHlslByKey.TryGetValue(cacheKey, out var existing))
            {
                return existing;
            }
            var rawHlsl = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(vfsPath));
            var normalizedHlsl = HlslDx12Shim.NormalizeHlslForDx12Dxc(rawHlsl, isComputeShader);
            var baseFile = Dx11IniSyntax.SanitizeFileName(Path.GetFileName(vfsPath.Replace('/', Path.DirectorySeparatorChar)));
            var outFile = $"{prefix}_{emittedCustomHlslByKey.Count + 1}_{baseFile}";
            File.WriteAllText(Path.Combine(outShadersDir, outFile), normalizedHlsl, new UTF8Encoding(false));
            emittedCustomHlslByKey[cacheKey] = outFile;
            return outFile;
        }

        foreach (var (uiBaseDir, uiName, uiBody) in allUiOverlayShaders)
        {
            var uiShaderRel = "shaders\\generic_draw_2d_dx12.hlsl";
            var vsM = Regex.Match(uiBody, @"^[ \t]*vs[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            var psM = Regex.Match(uiBody, @"^[ \t]*ps[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            var stagePathRaw = vsM.Success ? vsM.Groups[1].Value.Trim() : (psM.Success ? psM.Groups[1].Value.Trim() : null);
            var resolvedUiVfs = !string.IsNullOrEmpty(stagePathRaw) ? vfs.ResolvePath(uiBaseDir, stagePathRaw) : null;
            var useCustomUiHlsl = false;
            if (resolvedUiVfs is not null && vfs.HasBytes(resolvedUiVfs))
            {
                var uiHlslText = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(resolvedUiVfs));
                var uiFileName = Path.GetFileName(resolvedUiVfs);
                if (uiHlslText.Contains("VERTEX_SHADER", StringComparison.Ordinal)
                    && uiHlslText.Contains("PIXEL_SHADER", StringComparison.Ordinal)
                    && (!uiFileName.Equals("draw_2d.hlsl", StringComparison.OrdinalIgnoreCase)
                        || Regex.IsMatch(uiHlslText, @"IniParams\s*\[\s*(?:88|89|90|91)\s*\]")
                        || !Regex.IsMatch(uiHlslText, @"register\s*\(\s*t100\s*\)", RegexOptions.IgnoreCase)
                        || Regex.IsMatch(uiHlslText, @"register\s*\(\s*t(?!100\b|120\b)\d+\s*\)", RegexOptions.IgnoreCase)))
                {
                    var emittedUiFile = EmitNormalizedHlsl(resolvedUiVfs, "pb_ui", isComputeShader: false);
                    uiShaderRel = $@"shaders\{emittedUiFile}";
                    useCustomUiHlsl = true;
                }
            }
            if (!useCustomUiHlsl)
            {
                neededShaders.Add("generic_draw_2d_dx12.hlsl");
            }

            sb.AppendLine($"[{uiName}]");
            sb.AppendLine($"vs = {uiShaderRel}");
            sb.AppendLine($"ps = {uiShaderRel}");
            foreach (var rawLine in uiBody.Split(['\r', '\n']))
            {
                var t = rawLine.Trim();
                if (string.IsNullOrEmpty(t) || t.StartsWith(';')) continue;
                if (Regex.IsMatch(t, @"^(?:vs|ps|cs|hs|ds|gs)\s*=", RegexOptions.IgnoreCase)) continue;
                if (Regex.IsMatch(t, @"^run\s*=\s*BuiltInCommandList", RegexOptions.IgnoreCase)) continue;
                t = Regex.Replace(t, @"^(o0\s*=\s*set_viewport)\s+no_view_cache\s+(bb\b)", "$1 $2", RegexOptions.IgnoreCase);
                foreach (Match rm in Regex.Matches(t, @"\b(Resource[A-Za-z0-9_.-]+)\b"))
                {
                    referencedTextureResources.Add(rm.Groups[1].Value);
                }
                sb.AppendLine(t);
            }
            sb.AppendLine();
        }

        if (analysis.TextureComputeShaders is { Count: > 0 })
        {
            foreach (var texCs in analysis.TextureComputeShaders.Values)
            {
                var outCsFile = EmitNormalizedHlsl(texCs.HlslVfsPath, "pb_texcs", isComputeShader: true);
                sb.AppendLine($"[{texCs.Name}]");
                sb.AppendLine($@"cs = shaders\{outCsFile}");
                foreach (var rawLine in texCs.Body.Split(['\r', '\n']))
                {
                    var t = rawLine.Trim();
                    if (string.IsNullOrEmpty(t) || t.StartsWith(';')) continue;
                    if (Regex.IsMatch(t, @"^cs\s*=", RegexOptions.IgnoreCase)) continue;
                    foreach (Match rm in Regex.Matches(t, @"\b(Resource[A-Za-z0-9_.-]+)\b"))
                    {
                        referencedTextureResources.Add(rm.Groups[1].Value);
                    }
                    sb.AppendLine(t);
                }
                sb.AppendLine();
            }
        }

        foreach (var (_, csName, csBody) in allBlendCustomShaders)
        {
            if (!referencedBlendCustomShaders.Contains(csName)) continue;
            var rewritten = TranslateDrawBody(
                csBody,
                null,
                null,
                referencedTextureResources,
                knownResourceNames: knownResNames,
                is3dDrawSection: true,
                strippedSections: analysis.StrippedSectionNames,
                copyBlockedResources: nonFileCopyBlockedResources,
                useSharedCoreFallbackResources: options.UseSharedCoreFallbackResources,
                enableRabbitFxRouting: modUsesRabbitFx,
                ttlDrawingHelpers: ttlDrawingHelpers,
                ttlNeedsCallerMaskHelpers: ttlNeedsCallerMaskHelpers,
                preservedCbPatchResources: preservedCbPatchResources);
            rewritten = SanitizeCallerBlendCustomShader(rewritten);
            sb.AppendLine($"[{csName}]");
            sb.AppendLine(rewritten);
            sb.AppendLine();
        }

        if (needsOriginalT7)
        {
            sb.AppendLine("[Resource_OriginalT7]");
            sb.AppendLine();
        }

        // Track Resource* references directly inside [Present] and [Key*] (e.g. 2D help/overlay images like ResourceImageToRender).
        foreach (var line in mergedPresentLines.Concat(allKeySections.SelectMany(k => k.Body.Split(['\r', '\n']))))
        {
            var code = line.Split(';')[0];
            foreach (Match rm in Regex.Matches(code, @"\b(Resource[A-Za-z0-9_.-]+)\b"))
            {
                var rName = rm.Groups[1].Value;
                if (!uiSavedSlotResources.Contains(rName) && allResources.ContainsKey(rName))
                {
                    referencedTextureResources.Add(rName);
                }
            }
        }

        // Emit all referenced texture / auxiliary / persistent RWTexture2D resources and copy their files into PortTextures\.
        var emittedResourceNames = new HashSet<string>(emittedAuxVb1Resources.Values.Concat(emittedAuxIbResources.Values), StringComparer.OrdinalIgnoreCase);
        foreach (var resName in referencedTextureResources.OrderBy(r => r, StringComparer.OrdinalIgnoreCase))
        {
            if (!emittedResourceNames.Add(resName)) continue;
            if (!allResources.TryGetValue(resName, out var rInfo)) continue;
            if (!rInfo.Kv.TryGetValue("filename", out var rawFile))
            {
                sb.AppendLine($"[{rInfo.OrigName}]");
                var isRwTex = rInfo.Kv.TryGetValue("mode", out var modeVal) && modeVal.Equals("uav", StringComparison.OrdinalIgnoreCase)
                    || (rInfo.Kv.TryGetValue("type", out var typeVal) && typeVal.StartsWith("RWTexture2D", StringComparison.OrdinalIgnoreCase));
                if (isRwTex)
                {
                    var outType = rInfo.Kv.TryGetValue("type", out var origType) && origType.Equals("RWTexture2DArray", StringComparison.OrdinalIgnoreCase)
                        ? "RWTexture2DArray"
                        : "RWTexture2D";
                    sb.AppendLine($"type = {outType}");
                    foreach (var (k, v) in rInfo.Kv)
                    {
                        if (k.Equals("type", StringComparison.OrdinalIgnoreCase)) continue;
                        sb.AppendLine($"{k} = {v}");
                    }
                }
                else
                {
                    foreach (var (k, v) in rInfo.Kv) sb.AppendLine($"{k} = {v}");
                }
                sb.AppendLine();
                continue;
            }

            var assetVfs = vfs.ResolvePath(rInfo.BaseDir, rawFile);
            if (assetVfs is null) continue;
            var relWin = CopyAsset(assetVfs, "PortTextures", texDir);

            sb.AppendLine($"[{rInfo.OrigName}]");
            foreach (var (k, v) in rInfo.Kv)
            {
                if (k.Equals("filename", StringComparison.OrdinalIgnoreCase)) continue;
                sb.AppendLine($"{k} = {v}");
            }
            sb.AppendLine($"filename = {relWin}");
            sb.AppendLine();
        }

        if (!options.UseSharedCoreFallbackResources
            && (needsFlatNormalMap || referencedTextureResources.Contains("Resource_PB_FlatNormalMap"))
            && emittedResourceNames.Add("Resource_PB_FlatNormalMap"))
        {
            Directory.CreateDirectory(texDir);
            File.WriteAllBytes(Path.Combine(texDir, "FlatNormalMap.dds"), BuildFlatNormalMapDdsBytes());
            sb.AppendLine("[Resource_PB_FlatNormalMap]");
            sb.AppendLine(@"filename = PortTextures\FlatNormalMap.dds");
            sb.AppendLine();
        }

        if (!options.UseSharedCoreFallbackResources
            && (needsEmptyGlowMap || referencedTextureResources.Contains("Resource_PB_EmptyGlowMap"))
            && emittedResourceNames.Add("Resource_PB_EmptyGlowMap"))
        {
            Directory.CreateDirectory(texDir);
            File.WriteAllBytes(Path.Combine(texDir, "EmptyGlowMap.dds"), BuildEmptyGlowMapDdsBytes());
            sb.AppendLine("[Resource_PB_EmptyGlowMap]");
            sb.AppendLine(@"filename = PortTextures\EmptyGlowMap.dds");
            sb.AppendLine();
        }

        // Copy required generic skinning shaders (.cso).
        foreach (var shaderFile in neededShaders)
        {
            var srcShader = Path.Combine(shadersDir, shaderFile);
            if (!File.Exists(srcShader))
            {
                throw new InvalidOperationException($"找不到内置通用蒙皮着色器：{srcShader}");
            }
            File.Copy(srcShader, Path.Combine(outShadersDir, shaderFile), overwrite: true);
        }

        // Splice [Constants] (original + ShapeKey dirty-tracking globals + auto-synthesized undeclared DX11 variables) into placeholder and write port_v2.ini.
        var bodyPreviewForVarScan = sb.ToString();
        SynthesizeUndeclaredGlobalConstants(bodyPreviewForVarScan, seenGlobals, extraConstantsLines);
        var constantsSb = new StringBuilder();
        if (mergedConstantsLines.Count > 0 || extraConstantsLines.Count > 0)
        {
            constantsSb.AppendLine("[Constants]");
            foreach (var l in mergedConstantsLines) constantsSb.AppendLine(l);
            foreach (var l in extraConstantsLines) constantsSb.AppendLine(l);
        }
        var finalIniText = NormalizeIdentifierCasing(
            bodyPreviewForVarScan.Replace(";;__PB_CONSTANTS_PLACEHOLDER__", constantsSb.ToString().TrimEnd()));
        if (analysis.MatchedDraws.Count > 0 || analysis.MatchedPureTextures.Count > 0)
        {
            finalIniText = EnforceCharacterActiveKeyGating(finalIniText);
        }
        var entryIniPath = Path.Combine(pkgRoot, "port_v2.ini");
        File.WriteAllText(entryIniPath, finalIniText, new UTF8Encoding(false));

        // Copy preview image if provided or present in source archive.
        if (!string.IsNullOrWhiteSpace(options.PreviewImagePath) && File.Exists(options.PreviewImagePath))
        {
            var ext = Path.GetExtension(options.PreviewImagePath).ToLowerInvariant();
            if (ext is not (".jpg" or ".jpeg" or ".png")) ext = ".jpg";
            File.Copy(options.PreviewImagePath, Path.Combine(pkgRoot, "preview" + ext), overwrite: true);
        }
        else
        {
            var embeddedPreview = vfs.FindPreviewImageEntry();
            if (embeddedPreview is not null)
            {
                var ext = Path.GetExtension(embeddedPreview).ToLowerInvariant();
                if (ext is not (".jpg" or ".jpeg" or ".png")) ext = ".jpg";
                File.WriteAllBytes(Path.Combine(pkgRoot, "preview" + ext), vfs.ReadBytes(embeddedPreview));
            }
        }

        // Write standard dx12-mod.json manifest.
        var manifest = new
        {
            format = Dx12ModService.FormatId,
            id = modId,
            name = $"{modDisplayName} (DX12 {engineTag})",
            entry = "port_v2.ini",
            character = profile.DisplayName,
            sourceUrl = options.SourceUrl,
            notes = options.Notes ?? $"免 AI 自动转换（命中 {profile.DisplayName} / {skin.DisplayName}）"
        };
        File.WriteAllText(
            Path.Combine(pkgRoot, Dx12ModService.PackageManifestName),
            JsonSerializer.Serialize(manifest, JsonOptions),
            new UTF8Encoding(false));

        return new BuiltPackageInfo(modId, entryIniPath);
    }

    public static string TranslateDrawBody(
        string body,
        Dictionary<string, string>? slotMap,
        Dictionary<(int Count, int Start, int Base), (int Count, int Start, int Base)>? drawRemap,
        HashSet<string> referencedResources,
        Dictionary<string, string>? ibRenameMap = null,
        HashSet<string>? knownResourceNames = null,
        bool is3dDrawSection = true,
        Dictionary<int, (int Count, int Start, int Base)>? lineDrawRemap = null,
        HashSet<string>? strippedSections = null,
        HashSet<string>? copyBlockedResources = null,
        List<string>? conditionalIbPrependLines = null,
        bool useFaceOutlineRouting = false,
        HashSet<string>? referencedCustomShaders = null,
        HashSet<string>? uiSavedSlotResources = null,
        bool appendDrawAutoAfterConditionalIb = false,
        bool useSharedCoreFallbackResources = false,
        bool enableRabbitFxRouting = false,
        HashSet<string>? pbSlotSettingCmdLists = null,
        HashSet<string>? drawingCmdLists = null,
        bool initialHasPendingPbSlots = false,
        Dictionary<string, string>? vb1RenameMap = null,
        Dictionary<string, string>? vb0RenameMap = null,
        Dictionary<string, string>? vb2RenameMap = null,
        bool isTopLevelDrawOverride = false,
        HashSet<string>? ttlDrawingHelpers = null,
        HashSet<string>? ttlNeedsCallerMaskHelpers = null,
        HashSet<string>? preservedCbPatchResources = null)
    {
        var sb = new StringBuilder();
        var lines = body.Split(['\r', '\n']);
        int? ttlArg1 = null;
        int? ttlArg2 = null;
        int? ttlArg3 = null;
        var ttlUseAutoDraw = false;
        string? activeTtlMaskKey = null;
        string? persistentTtlMaskExpr = null;
        var ttlMaskEmittedForCurrentDraw = false;
        var ttlFlowStack = new Stack<(string? EntryMask, bool EntryEmitted, bool BranchConsumedMask)>();
        string? prevTtlMaskKey = null;
        string? prevTtlChannelExpr = null;
        string? prevTtlInvertExpr = null;
        string? curTtlChannelExpr = null;
        string? curTtlInvertExpr = null;
        var hasPendingPbSlots = initialHasPendingPbSlots;
        var hasFlushedPbSlotsOnce = false;
        var routeRfx = useSharedCoreFallbackResources && enableRabbitFxRouting;
        var bodyUsesTtl = useSharedCoreFallbackResources
            && (Regex.IsMatch(body, @"Resource\\TTL\\TransparencyTex\b", RegexOptions.IgnoreCase)
                || Dx11IniSyntax.TtlDrawRunRegex.IsMatch(body)
                || Dx11IniSyntax.TtlDirectiveRegex.IsMatch(body));
        var controlFlowDepth = 0;

        void FlushPendingPbSlots(string indent)
        {
            if (useSharedCoreFallbackResources && hasPendingPbSlots)
            {
                sb.AppendLine($"{indent}run = {Dx12ModService.SharedSetTexturesCommandListName}");
                hasPendingPbSlots = false;
                if (controlFlowDepth == 0)
                {
                    hasFlushedPbSlotsOnce = true;
                }
            }
        }

        void EmitDrawIndexedOrRfx(string indent, int? count = null, int? start = null, int? baseVertex = null)
        {
            if (routeRfx)
            {
                if (count is null)
                {
                    sb.AppendLine($"{indent}{Dx12ModService.SharedRfxAutoVarName} = 1");
                    sb.AppendLine($"{indent}run = {Dx12ModService.SharedRfxDrawCommandListName}");
                }
                else
                {
                    var resolvedStart = start ?? 0;
                    var resolvedBase = baseVertex ?? 0;
                    sb.AppendLine($"{indent}{Dx12ModService.SharedRfxCountVarName} = {count.Value}");
                    sb.AppendLine($"{indent}{Dx12ModService.SharedRfxStartVarName} = {resolvedStart}");
                    if (resolvedBase != 0)
                    {
                        sb.AppendLine($"{indent}{Dx12ModService.SharedRfxBaseVarName} = {resolvedBase}");
                    }
                    sb.AppendLine($"{indent}run = {Dx12ModService.SharedRfxDrawCommandListName}");
                }
            }
            else if (count is null)
            {
                sb.AppendLine($"{indent}drawindexed = auto");
            }
            else
            {
                sb.AppendLine($"{indent}drawindexed = {count.Value}, {start ?? 0}, {baseVertex ?? 0}");
            }
        }

        string? pendingConditionalAutoDrawIndent = null;
        var pendingConditionalAutoDrawDepth = -1;

        void FlushPendingConditionalAutoDraw()
        {
            if (pendingConditionalAutoDrawIndent is not null)
            {
                FlushPendingPbSlots(pendingConditionalAutoDrawIndent);
                EmitDrawIndexedOrRfx(pendingConditionalAutoDrawIndent);
                pendingConditionalAutoDrawIndent = null;
                pendingConditionalAutoDrawDepth = -1;
            }
        }

        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var rawLine = lines[lineIdx];
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;

            if (Regex.IsMatch(trimmed, @"^if\b", RegexOptions.IgnoreCase))
            {
                // If top-level PB texture slots (e.g. from XXMI v1.8.8 `ps-t[Filter*]` or helper CommandLists)
                // were staged before a conditional draw branch (`if $toggle == 0; DrawIndexed = ...; endif`),
                // flush `CommandList\PB\SetTextures` at depth 0 BEFORE entering `if` so all sibling branches
                // receive the bound textures even when the first branch condition is false.
                if (is3dDrawSection && hasPendingPbSlots && controlFlowDepth == 0)
                {
                    var lookDepth = 0;
                    var blockHasDraw = false;
                    var blockSetsPbSlotBeforeDraw = false;
                    for (var li = lineIdx + 1; li < lines.Length; li++)
                    {
                        var lt = lines[li].Trim();
                        if (string.IsNullOrEmpty(lt) || lt.StartsWith(';')) continue;
                        if (Regex.IsMatch(lt, @"^if\b", RegexOptions.IgnoreCase)) { lookDepth++; continue; }
                        if (Regex.IsMatch(lt, @"^endif\b", RegexOptions.IgnoreCase))
                        {
                            if (lookDepth == 0) break;
                            lookDepth--;
                            continue;
                        }
                        if (!blockHasDraw && (Dx11IniSyntax.ZzmiSlotRegex.IsMatch(lines[li]) || Dx11IniSyntax.PsFilterSlotRegex.IsMatch(lines[li])))
                        {
                            blockSetsPbSlotBeforeDraw = true;
                        }
                        var lookRunMatch = drawingCmdLists is not null
                            ? Regex.Match(lt, @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.IgnoreCase)
                            : Match.Empty;
                        if (Dx11IniSyntax.DrawIndexedRegex.IsMatch(lines[li])
                            || Regex.IsMatch(lt, @"^drawindexed\s*=\s*auto\b", RegexOptions.IgnoreCase)
                            || Regex.IsMatch(lt, @"^ib\s*=\s*(?!null\b)\S+", RegexOptions.IgnoreCase)
                            || Dx11IniSyntax.TtlDrawRunRegex.IsMatch(lines[li])
                            || Dx11IniSyntax.RabbitFxRunRegex.IsMatch(lines[li])
                            || (lookRunMatch.Success && drawingCmdLists!.Contains(lookRunMatch.Groups[1].Value.Trim())))
                        {
                            blockHasDraw = true;
                            break;
                        }
                    }

                    if (blockHasDraw && !blockSetsPbSlotBeforeDraw)
                    {
                        var ifIndent = Regex.Match(rawLine, @"^[ \t]*").Value;
                        FlushPendingPbSlots(ifIndent);
                    }
                }
                ttlFlowStack.Push((persistentTtlMaskExpr, ttlMaskEmittedForCurrentDraw, false));
                controlFlowDepth++;
            }
            else if (Regex.IsMatch(trimmed, @"^(?:elif|else\s+if|else)\b", RegexOptions.IgnoreCase))
            {
                if (pendingConditionalAutoDrawIndent is not null && controlFlowDepth <= pendingConditionalAutoDrawDepth)
                {
                    FlushPendingConditionalAutoDraw();
                }
                if (controlFlowDepth == 0 && Regex.IsMatch(trimmed, @"^(?:elif|else\s+if)\b", RegexOptions.IgnoreCase))
                {
                    // Promote orphaned top-level `elif`/`else if` to `if` so control-flow depth and
                    // TTL mask scoping stay balanced through translation and peephole optimization.
                    rawLine = Regex.Replace(rawLine, @"^([ \t]*)(?:elif|else[ \t]+if)\b", "$1if", RegexOptions.IgnoreCase);
                    trimmed = rawLine.Trim();
                    ttlFlowStack.Push((persistentTtlMaskExpr, ttlMaskEmittedForCurrentDraw, false));
                    controlFlowDepth++;
                }
                else if (ttlFlowStack.Count > 0)
                {
                    var (entryMask, entryEmitted, branchConsumed) = ttlFlowStack.Pop();
                    var anyConsumed = branchConsumed || (entryEmitted && !ttlMaskEmittedForCurrentDraw);
                    ttlFlowStack.Push((entryMask, entryEmitted, anyConsumed));
                    persistentTtlMaskExpr = entryMask;
                    ttlMaskEmittedForCurrentDraw = entryEmitted;
                }
            }
            else if (Regex.IsMatch(trimmed, @"^endif\b", RegexOptions.IgnoreCase))
            {
                if (pendingConditionalAutoDrawIndent is not null && controlFlowDepth <= pendingConditionalAutoDrawDepth)
                {
                    FlushPendingConditionalAutoDraw();
                }
                if (controlFlowDepth > 0)
                {
                    controlFlowDepth--;
                    if (ttlFlowStack.Count > 0)
                    {
                        var (entryMask, entryEmitted, branchConsumed) = ttlFlowStack.Pop();
                        var anyConsumed = branchConsumed || (entryEmitted && !ttlMaskEmittedForCurrentDraw);
                        persistentTtlMaskExpr = entryMask;
                        ttlMaskEmittedForCurrentDraw = anyConsumed ? false : entryEmitted;
                    }
                }
            }

            // Phase 3A/3B: ZZMI TTLib native DX12 per-pixel TransparencyTex + uniform alpha translucency routing
            // (when shared pb_core.ini is mounted) or safe opaque degradation (when standalone without pb_core.ini).
            var ttlMaskTexMatch = Regex.Match(rawLine, @"^([ \t]*)Resource\\TTL\\TransparencyTex[ \t]*=[ \t]*([^;\r\n]+)", RegexOptions.IgnoreCase);
            if (ttlMaskTexMatch.Success)
            {
                if (useSharedCoreFallbackResources)
                {
                    var maskIndent = ttlMaskTexMatch.Groups[1].Value;
                    var maskExpr = ttlMaskTexMatch.Groups[2].Value.Trim();
                    if (!string.IsNullOrEmpty(maskExpr))
                    {
                        foreach (Match rm in Regex.Matches(maskExpr, @"\b(Resource[A-Za-z0-9_.-]+)\b"))
                        {
                            referencedResources.Add(rm.Groups[1].Value);
                        }
                        var isNullMask = maskExpr.Equals("null", StringComparison.OrdinalIgnoreCase);
                        var normalizedMaskExpr = isNullMask
                            || maskExpr.StartsWith("ref ", StringComparison.OrdinalIgnoreCase)
                            || maskExpr.StartsWith("copy", StringComparison.OrdinalIgnoreCase)
                            ? maskExpr
                            : $"ref {maskExpr}";
                        activeTtlMaskKey = isNullMask ? null : normalizedMaskExpr;
                        persistentTtlMaskExpr = isNullMask ? null : normalizedMaskExpr;
                        ttlMaskEmittedForCurrentDraw = !isNullMask;
                        sb.AppendLine($"{maskIndent}{Dx12ModService.SharedTtlMaskTexResourceName} = {normalizedMaskExpr}");
                        sb.AppendLine($"{maskIndent}{Dx12ModService.SharedTtlHasMaskVarName} = {(isNullMask ? "0" : "1")}");
                    }
                }
                continue;
            }
            var ttlCutoutTexMatch = Regex.Match(rawLine, @"^([ \t]*)Resource\\TTL\\CutoutTex[ \t]*=[ \t]*([^;\r\n]+)", RegexOptions.IgnoreCase);
            if (ttlCutoutTexMatch.Success)
            {
                if (useSharedCoreFallbackResources)
                {
                    var cutoutIndent = ttlCutoutTexMatch.Groups[1].Value;
                    var cutoutExpr = ttlCutoutTexMatch.Groups[2].Value.Trim();
                    if (!string.IsNullOrEmpty(cutoutExpr))
                    {
                        foreach (Match rm in Regex.Matches(cutoutExpr, @"\b(Resource[A-Za-z0-9_.-]+)\b"))
                        {
                            referencedResources.Add(rm.Groups[1].Value);
                        }
                        var isNullCutout = cutoutExpr.Equals("null", StringComparison.OrdinalIgnoreCase);
                        var normalizedCutoutExpr = isNullCutout
                            || cutoutExpr.StartsWith("ref ", StringComparison.OrdinalIgnoreCase)
                            || cutoutExpr.StartsWith("copy", StringComparison.OrdinalIgnoreCase)
                            ? cutoutExpr
                            : $"ref {cutoutExpr}";
                        sb.AppendLine($"{cutoutIndent}{Dx12ModService.SharedTtlCutoutTexResourceName} = {normalizedCutoutExpr}");
                        sb.AppendLine($"{cutoutIndent}{Dx12ModService.SharedTtlHasCutoutVarName} = {(isNullCutout ? "0" : "1")}");
                    }
                }
                continue;
            }
            var ttlAlphaMatch = Regex.Match(rawLine, @"^([ \t]*)\$\\TTL\\(enabled|alpha|mask_channel|mask_invert|split_sheer|v|mask_discard_threshold)[ \t]*=[ \t]*([^;\r\n]+)", RegexOptions.IgnoreCase);
            if (ttlAlphaMatch.Success)
            {
                if (useSharedCoreFallbackResources)
                {
                    var paramIndent = ttlAlphaMatch.Groups[1].Value;
                    var paramName = ttlAlphaMatch.Groups[2].Value.ToLowerInvariant();
                    var paramExpr = ttlAlphaMatch.Groups[3].Value.Trim();
                    if (!string.IsNullOrEmpty(paramExpr))
                    {
                        if (paramName == "mask_channel" && paramExpr != "-1")
                        {
                            curTtlChannelExpr = paramExpr;
                        }
                        else if (paramName == "mask_invert" && paramExpr != "-1")
                        {
                            curTtlInvertExpr = paramExpr;
                        }

                        var targetVar = paramName switch
                        {
                            "enabled" => Dx12ModService.SharedTtlEnabledVarName,
                            "alpha" => Dx12ModService.SharedTtlAlphaVarName,
                            "mask_channel" => paramExpr == "-1" ? null : Dx12ModService.SharedTtlMaskChannelVarName,
                            "mask_invert" => paramExpr == "-1" ? null : Dx12ModService.SharedTtlMaskInvertVarName,
                            "split_sheer" => Dx12ModService.SharedTtlSplitSheerVarName,
                            "v" => Dx12ModService.SharedTtlVVarName,
                            "mask_discard_threshold" => Dx12ModService.SharedTtlThresholdVarName,
                            _ => null,
                        };
                        if (targetVar is not null)
                        {
                            sb.AppendLine($"{paramIndent}{targetVar} = {paramExpr}");
                        }
                    }
                }
                continue;
            }
            var ttlArgMatch = Regex.Match(trimmed, @"^\$\\TTL\\(_1|_2|_3|use_auto_draw)[ \t]*=[ \t]*(-?\d+)", RegexOptions.IgnoreCase);
            if (ttlArgMatch.Success && int.TryParse(ttlArgMatch.Groups[2].Value, out var ttlVal))
            {
                switch (ttlArgMatch.Groups[1].Value.ToLowerInvariant())
                {
                    case "_1": ttlArg1 = ttlVal; break;
                    case "_2": ttlArg2 = ttlVal; break;
                    case "_3": ttlArg3 = ttlVal; break;
                    case "use_auto_draw": ttlUseAutoDraw = ttlVal != 0; break;
                }
                continue;
            }
            var ttlDrawMatch = Dx11IniSyntax.TtlDrawRunRegex.Match(rawLine);
            if (ttlDrawMatch.Success)
            {
                var ttlIndent = ttlDrawMatch.Groups[1].Value;
                FlushPendingPbSlots(ttlIndent);
                if (useSharedCoreFallbackResources && persistentTtlMaskExpr is not null)
                {
                    if (!ttlMaskEmittedForCurrentDraw)
                    {
                        sb.AppendLine($"{ttlIndent}{Dx12ModService.SharedTtlMaskTexResourceName} = {persistentTtlMaskExpr}");
                        sb.AppendLine($"{ttlIndent}{Dx12ModService.SharedTtlHasMaskVarName} = 1");
                    }
                    activeTtlMaskKey ??= persistentTtlMaskExpr;
                }
                if (useSharedCoreFallbackResources && activeTtlMaskKey is not null)
                {
                    var sameMask = prevTtlMaskKey is not null
                        && string.Equals(activeTtlMaskKey, prevTtlMaskKey, StringComparison.OrdinalIgnoreCase);
                    if (curTtlChannelExpr is null && sameMask && prevTtlChannelExpr is not null)
                    {
                        sb.AppendLine($"{ttlIndent}{Dx12ModService.SharedTtlMaskChannelVarName} = {prevTtlChannelExpr}");
                    }
                    if (curTtlInvertExpr is null && sameMask && prevTtlInvertExpr is not null)
                    {
                        sb.AppendLine($"{ttlIndent}{Dx12ModService.SharedTtlMaskInvertVarName} = {prevTtlInvertExpr}");
                    }
                    prevTtlMaskKey = activeTtlMaskKey;
                    prevTtlChannelExpr = curTtlChannelExpr ?? (sameMask ? prevTtlChannelExpr : "0");
                    prevTtlInvertExpr = curTtlInvertExpr ?? (sameMask ? prevTtlInvertExpr : "0");
                }
                else
                {
                    prevTtlMaskKey = null;
                    prevTtlChannelExpr = null;
                    prevTtlInvertExpr = null;
                }
                if (ttlArg1 is > 0)
                {
                    var key = (ttlArg1.Value, ttlArg2 ?? 0, ttlArg3 ?? 0);
                    var (finalCount, finalStart, finalBase) = drawRemap is not null && drawRemap.TryGetValue(key, out var mapped)
                        ? mapped
                        : key;
                    if (useSharedCoreFallbackResources)
                    {
                        sb.AppendLine($"{ttlIndent}{Dx12ModService.SharedTtlCountVarName} = {finalCount}");
                        sb.AppendLine($"{ttlIndent}{Dx12ModService.SharedTtlStartVarName} = {finalStart}");
                        sb.AppendLine($"{ttlIndent}{Dx12ModService.SharedTtlBaseVarName} = {finalBase}");
                        sb.AppendLine($"{ttlIndent}{Dx12ModService.SharedTtlAutoVarName} = 0");
                        sb.AppendLine($"{ttlIndent}run = {Dx12ModService.SharedTtlDrawCommandListName}");
                    }
                    else
                    {
                        sb.AppendLine($"{ttlIndent}drawindexed = {finalCount}, {finalStart}, {finalBase}");
                    }
                }
                else if (ttlUseAutoDraw)
                {
                    if (useSharedCoreFallbackResources)
                    {
                        sb.AppendLine($"{ttlIndent}{Dx12ModService.SharedTtlAutoVarName} = 1");
                        sb.AppendLine($"{ttlIndent}run = {Dx12ModService.SharedTtlDrawCommandListName}");
                    }
                    else
                    {
                        sb.AppendLine($"{ttlIndent}drawindexed = auto");
                    }
                }
                else if (ttlArg1 is null)
                {
                    if (useSharedCoreFallbackResources)
                    {
                        if (ttlArg2 is not null)
                        {
                            sb.AppendLine($"{ttlIndent}{Dx12ModService.SharedTtlStartVarName} = {ttlArg2.Value}");
                        }
                        if (ttlArg3 is not null)
                        {
                            sb.AppendLine($"{ttlIndent}{Dx12ModService.SharedTtlBaseVarName} = {ttlArg3.Value}");
                        }
                        sb.AppendLine($"{ttlIndent}if {Dx12ModService.SharedTtlCountVarName} <= 0");
                        sb.AppendLine($"{ttlIndent}    {Dx12ModService.SharedTtlAutoVarName} = 1");
                        sb.AppendLine($"{ttlIndent}endif");
                        sb.AppendLine($"{ttlIndent}run = {Dx12ModService.SharedTtlDrawCommandListName}");
                    }
                    else
                    {
                        sb.AppendLine($"{ttlIndent}drawindexed = auto");
                    }
                }
                ttlArg1 = null;
                ttlArg2 = null;
                ttlArg3 = null;
                ttlUseAutoDraw = false;
                activeTtlMaskKey = null;
                ttlMaskEmittedForCurrentDraw = false;
                curTtlChannelExpr = null;
                curTtlInvertExpr = null;
                continue;
            }
            if (Dx11IniSyntax.TtlDirectiveRegex.IsMatch(trimmed))
            {
                continue;
            }

            // Rewrite `ib = Resource...` in-place when ibRenameMap is supplied (handles single, multi-IB, and conditional geometry sections!).
            var ibMatch = Regex.Match(rawLine, @"^([ \t]*)ib[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (ibMatch.Success)
            {
                var srcIb = ibMatch.Groups[2].Value.Trim();
                if (ibRenameMap is not null && ibRenameMap.TryGetValue(srcIb, out var dstIb))
                {
                    var ibIndent = ibMatch.Groups[1].Value;
                    if (conditionalIbPrependLines is { Count: > 0 })
                    {
                        foreach (var prep in conditionalIbPrependLines)
                        {
                            foreach (var prepSub in prep.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                            {
                                sb.AppendLine($"{ibIndent}{prepSub}");
                            }
                        }
                    }
                    sb.AppendLine($"{ibIndent}ib = {dstIb}");
                    if (appendDrawAutoAfterConditionalIb)
                    {
                        FlushPendingConditionalAutoDraw();
                        pendingConditionalAutoDrawIndent = ibIndent;
                        pendingConditionalAutoDrawDepth = controlFlowDepth;
                    }
                }
                continue;
            }

            // Rewrite `vb0 = ResourceXVB0` in-place when vb0RenameMap is supplied (cross-part borrowed skinned VB0).
            var vb0Match = Regex.Match(rawLine, @"^([ \t]*)vb0[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (vb0Match.Success)
            {
                var srcVb0 = vb0Match.Groups[2].Value.Trim();
                if (vb0RenameMap is not null && vb0RenameMap.TryGetValue(srcVb0, out var dstVb0))
                {
                    sb.AppendLine($"{vb0Match.Groups[1].Value}vb0 = {dstVb0}");
                    sb.AppendLine($"{vb0Match.Groups[1].Value}vb3 = {dstVb0}");
                }
                continue;
            }

            // Rewrite `vb1 = Resource...` in-place when vb1RenameMap is supplied (handles per-subdraw UV atlas swaps such as ChestUV/GarmentUV/ZipUV).
            var vb1Match = Regex.Match(rawLine, @"^([ \t]*)vb1[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (vb1Match.Success)
            {
                var srcVb1 = vb1Match.Groups[2].Value.Trim();
                if (vb1RenameMap is not null && vb1RenameMap.TryGetValue(srcVb1, out var dstVb1))
                {
                    sb.AppendLine($"{vb1Match.Groups[1].Value}vb1 = {dstVb1}");
                }
                continue;
            }

            // Rewrite `vb2 = Resource...` in-place when vb2RenameMap is supplied (cross-part borrowed Blend buffer).
            var vb2Match = Regex.Match(rawLine, @"^([ \t]*)vb2[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (vb2Match.Success)
            {
                var srcVb2 = vb2Match.Groups[2].Value.Trim();
                if (vb2RenameMap is not null && vb2RenameMap.TryGetValue(srcVb2, out var dstVb2))
                {
                    sb.AppendLine($"{vb2Match.Groups[1].Value}vb2 = {dstVb2}");
                }
                continue;
            }

            // Drop DX11 header/routing directives and uninstalled DX11 RabbitFX calls (preserve standard RabbitFX PBR texture slots for ZzmiSlotRegex below).
            if (Regex.IsMatch(trimmed, @"^(?:hash|match_first_index|match_index_count|match_priority|handling|vb[0-3]|checktextureoverride)\s*=", RegexOptions.IgnoreCase))
            {
                continue;
            }
            if (ExternalLibraryAdapter.TryRewriteZzmiSetTexturesRun(rawLine, useSharedCoreFallbackResources, out var rewrittenSetTex))
            {
                if (rewrittenSetTex is not null)
                {
                    var isPhasedSetTex = Regex.IsMatch(trimmed, @"^(?:pre|post)\b", RegexOptions.IgnoreCase);
                    var shouldEmitSetTex = !isTopLevelDrawOverride
                        || isPhasedSetTex
                        || hasPendingPbSlots
                        || (!hasFlushedPbSlotsOnce && (routeRfx || bodyUsesTtl));
                    if (shouldEmitSetTex)
                    {
                        sb.AppendLine(rewrittenSetTex);
                        hasPendingPbSlots = false;
                        if (!isPhasedSetTex && controlFlowDepth == 0)
                        {
                            hasFlushedPbSlotsOnce = true;
                        }
                    }
                }
                continue;
            }

            // Native DX12 RabbitFX FXMap (cutout/translucency) & GlowMap (HDR bloom + HSV/interpolate) routing via shared pb_core.ini.
            if (routeRfx)
            {
                var rfxFxTexMatch = Regex.Match(
                    rawLine,
                    @"^([ \t]*)(?:Resource\\RabbitFX\\FXMap|ps-t18)[ \t]*=[ \t]*(?:ref[ \t]+|copy[ \t]+)?([^\s;]+)",
                    RegexOptions.IgnoreCase);
                if (rfxFxTexMatch.Success)
                {
                    var rfxIndent = rfxFxTexMatch.Groups[1].Value;
                    var fxRes = rfxFxTexMatch.Groups[2].Value.Trim();
                    if (fxRes.Equals("null", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.AppendLine($"{rfxIndent}{Dx12ModService.SharedRfxPendingMaskResourceName} = null");
                        sb.AppendLine($"{rfxIndent}{Dx12ModService.SharedRfxPendingHasFxVarName} = 0");
                    }
                    else if (knownResourceNames is null || knownResourceNames.Contains(fxRes))
                    {
                        referencedResources.Add(fxRes);
                        sb.AppendLine($"{rfxIndent}{Dx12ModService.SharedRfxPendingMaskResourceName} = ref {fxRes}");
                        sb.AppendLine($"{rfxIndent}{Dx12ModService.SharedRfxPendingHasFxVarName} = 1");
                    }
                    continue;
                }

                var rfxGlowTexMatch = Regex.Match(
                    rawLine,
                    @"^([ \t]*)(?:Resource\\RabbitFX\\GlowMap|ps-t17)[ \t]*=[ \t]*(?:ref[ \t]+|copy[ \t]+)?([^\s;]+)",
                    RegexOptions.IgnoreCase);
                if (rfxGlowTexMatch.Success)
                {
                    var rfxIndent = rfxGlowTexMatch.Groups[1].Value;
                    var glowRes = rfxGlowTexMatch.Groups[2].Value.Trim();
                    if (glowRes.Equals("null", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.AppendLine($"{rfxIndent}{Dx12ModService.SharedRfxPendingGlowResourceName} = null");
                        sb.AppendLine($"{rfxIndent}{Dx12ModService.SharedRfxPendingHasGlowVarName} = 0");
                    }
                    else if (knownResourceNames is null || knownResourceNames.Contains(glowRes))
                    {
                        referencedResources.Add(glowRes);
                        sb.AppendLine($"{rfxIndent}{Dx12ModService.SharedRfxPendingGlowResourceName} = ref {glowRes}");
                        sb.AppendLine($"{rfxIndent}{Dx12ModService.SharedRfxPendingHasGlowVarName} = 1");
                    }
                    continue;
                }

                var rfxParamMatch = Regex.Match(
                    rawLine,
                    @"^([ \t]*)\$\\RabbitFX\\(brightness|interpolate|h|s|v)[ \t]*=[ \t]*([^;\r\n]+)",
                    RegexOptions.IgnoreCase);
                if (rfxParamMatch.Success)
                {
                    var rfxIndent = rfxParamMatch.Groups[1].Value;
                    var paramKey = rfxParamMatch.Groups[2].Value.ToLowerInvariant();
                    var paramVal = ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(rfxParamMatch.Groups[3].Value.Trim());
                    if (!string.IsNullOrEmpty(paramVal))
                    {
                        var dstVar = paramKey switch
                        {
                            "brightness" => Dx12ModService.SharedRfxPendingBrightnessVarName,
                            "interpolate" => Dx12ModService.SharedRfxPendingInterpolateVarName,
                            "h" => Dx12ModService.SharedRfxPendingHVarName,
                            "s" => Dx12ModService.SharedRfxPendingSVarName,
                            "v" => Dx12ModService.SharedRfxPendingVVarName,
                            _ => null
                        };
                        if (dstVar is not null)
                        {
                            sb.AppendLine($"{rfxIndent}{dstVar} = {paramVal}");
                        }
                    }
                    continue;
                }

                var rfxRunMatch = Dx11IniSyntax.RabbitFxRunRegex.Match(rawLine);
                if (rfxRunMatch.Success)
                {
                    var rfxIndent = rfxRunMatch.Groups[1].Value;
                    FlushPendingPbSlots(rfxIndent);
                    sb.AppendLine($"{rfxIndent}run = {Dx12ModService.SharedRfxRunCommandListName}");
                    continue;
                }
            }

            if (ExternalLibraryAdapter.ShouldDropExternalStatementLine(trimmed, rawLine, preserveStandardRabbitFxPbrSlots: true))
            {
                continue;
            }

            rawLine = ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(rawLine);
            trimmed = rawLine.Trim();

            // Strip calls to stripped sections (e.g. translated ShapeKey/LiveMorph CS, GS text shaders, or missing external helpers),
            // and record referenced non-HLSL CustomShaders.
            var runMatch = Regex.Match(trimmed, @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.IgnoreCase);
            if (runMatch.Success)
            {
                var runTarget = runMatch.Groups[1].Value.Trim();
                if (strippedSections is not null && strippedSections.Contains(runTarget))
                {
                    continue;
                }
                if (referencedCustomShaders is not null && runTarget.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
                {
                    referencedCustomShaders.Add(runTarget);
                }
                if (useSharedCoreFallbackResources && drawingCmdLists is not null && drawingCmdLists.Contains(runTarget))
                {
                    var runIndent = Regex.Match(rawLine, @"^[ \t]*").Value;
                    FlushPendingPbSlots(runIndent);
                }
                if (useSharedCoreFallbackResources && ttlDrawingHelpers is not null && ttlDrawingHelpers.Contains(runTarget))
                {
                    var runIndent = Regex.Match(rawLine, @"^[ \t]*").Value;
                    FlushPendingPbSlots(runIndent);
                    if (persistentTtlMaskExpr is not null
                        && !ttlMaskEmittedForCurrentDraw
                        && (ttlNeedsCallerMaskHelpers is null || ttlNeedsCallerMaskHelpers.Contains(runTarget)))
                    {
                        sb.AppendLine($"{runIndent}{Dx12ModService.SharedTtlMaskTexResourceName} = {persistentTtlMaskExpr}");
                        sb.AppendLine($"{runIndent}{Dx12ModService.SharedTtlHasMaskVarName} = 1");
                    }
                    if (ttlArg1 is > 0)
                    {
                        var key = (ttlArg1.Value, ttlArg2 ?? 0, ttlArg3 ?? 0);
                        var (finalCount, finalStart, finalBase) = drawRemap is not null && drawRemap.TryGetValue(key, out var mapped)
                            ? mapped
                            : key;
                        sb.AppendLine($"{runIndent}{Dx12ModService.SharedTtlCountVarName} = {finalCount}");
                        sb.AppendLine($"{runIndent}{Dx12ModService.SharedTtlStartVarName} = {finalStart}");
                        sb.AppendLine($"{runIndent}{Dx12ModService.SharedTtlBaseVarName} = {finalBase}");
                        sb.AppendLine($"{runIndent}{Dx12ModService.SharedTtlAutoVarName} = 0");
                        ttlArg1 = null;
                        ttlArg2 = null;
                        ttlArg3 = null;
                        ttlUseAutoDraw = false;
                    }
                    else if (ttlUseAutoDraw)
                    {
                        sb.AppendLine($"{runIndent}{Dx12ModService.SharedTtlAutoVarName} = 1");
                        ttlUseAutoDraw = false;
                    }
                    // Any helper that executes CommandList\PB\TTLDraw clears pb_core's TTLMaskTex at the end.
                    ttlMaskEmittedForCurrentDraw = false;
                }
                if (useSharedCoreFallbackResources && pbSlotSettingCmdLists is not null && pbSlotSettingCmdLists.Contains(runTarget))
                {
                    hasPendingPbSlots = true;
                }
            }

            // Strip illegal DX11 `DestScratchOrRwTexture = copy SourceResource` assignments (e.g. BC7 -> R8G8B8A8 UAV or stripped GS text buffer copies).
            var copyResMatch = Regex.Match(trimmed, @"^(Resource[^\s=]+)[ \t]*=[ \t]*copy\b", RegexOptions.IgnoreCase);
            if (copyResMatch.Success
                && copyBlockedResources is not null
                && copyBlockedResources.Contains(copyResMatch.Groups[1].Value.Trim())
                && preservedCbPatchResources?.Contains(copyResMatch.Groups[1].Value.Trim()) != true)
            {
                continue;
            }

            // Neutralize DX11 per-instance @vb0 / @so0 pointer, #Pool* lookup, and cross-part vs-cb* swap boilerplate in 3D draw sections
            // (DX12 v3 PreSkin + CrossPartSo0Merge already produce unified pre-skinned buffers; swapping vs-cb1 to an empty DX11 capture corrupts vertices).
            // Exception: preserve CBV-patch capture/copy/restore lines for V4-compiled CbvPatchCompute shaders.
            if (is3dDrawSection)
            {
                if (Regex.IsMatch(trimmed, @"#Pool[A-Za-z0-9_.-]+\[", RegexOptions.IgnoreCase))
                {
                    continue;
                }
                var cbAssignMatch = Regex.Match(
                    trimmed,
                    @"^(?:pre[ \t]+|post[ \t]+)?(?:(?:vs|ps)-cb\d+[ \t]*=[ \t]*(?:(?:ref|copy)[ \t]+)?([^\s;]+)|(Resource[^\s=]+)[ \t]*=[ \t]*(?:ref|copy)[ \t]+(?:vs|ps)-cb\d+\b)",
                    RegexOptions.IgnoreCase);
                if (cbAssignMatch.Success)
                {
                    var cbRes = cbAssignMatch.Groups[1].Success
                        ? cbAssignMatch.Groups[1].Value.Trim()
                        : cbAssignMatch.Groups[2].Value.Trim();
                    if (preservedCbPatchResources is not null && preservedCbPatchResources.Contains(cbRes))
                    {
                        referencedResources.Add(cbRes);
                        sb.AppendLine(rawLine.TrimEnd());
                        continue;
                    }
                    continue;
                }
                if (Regex.IsMatch(trimmed, @"^local[ \t]+\$[A-Za-z0-9_]+[ \t]*=[ \t]*@(?:vb\d+|so\d+)\b", RegexOptions.IgnoreCase))
                {
                    sb.AppendLine(Regex.Replace(rawLine.TrimEnd(), @"@(?:vb\d+|so\d+)\b", "0", RegexOptions.IgnoreCase));
                    continue;
                }
            }

            // Strip DX11 2D UI high-slot save captures (`ResourceSaved = ref ps-t127`) and their cleanup (`ResourceSaved = null`).
            var saveUiSlotMatch = Regex.Match(trimmed, @"^(?:pre[ \t]+|post[ \t]+)?(Resource[^\s=]+)[ \t]*=[ \t]*ref[ \t]+(?:ps|vs)-t(\d+)\b", RegexOptions.IgnoreCase);
            if (saveUiSlotMatch.Success
                && int.TryParse(saveUiSlotMatch.Groups[2].Value, out var savedSlotNum)
                && savedSlotNum >= 50
                && (!is3dDrawSection || uiSavedSlotResources?.Contains(saveUiSlotMatch.Groups[1].Value.Trim()) == true))
            {
                continue;
            }
            var clearUiSavedMatch = Regex.Match(trimmed, @"^(?:pre[ \t]+|post[ \t]+)?(Resource[^\s=]+)[ \t]*=[ \t]*null\b", RegexOptions.IgnoreCase);
            if (clearUiSavedMatch.Success && uiSavedSlotResources?.Contains(clearUiSavedMatch.Groups[1].Value.Trim()) == true)
            {
                continue;
            }

            // Translate Resource\ZZMI\Diffuse|NormalMap|LightMap|MaterialMap|GlowMap = ref/copy X -> ps-t3/4/5/6/7 = X (skipping Outline Pass ps == 2!).
            var zzmi = Dx11IniSyntax.ZzmiSlotRegex.Match(rawLine);
            if (zzmi.Success)
            {
                var indent = zzmi.Groups[1].Value;
                var kind = zzmi.Groups[2].Value;
                var resName = MapZzmiBuiltinResource(zzmi.Groups[3].Value.Trim(), useSharedCoreFallbackResources);
                var isNullRes = resName.Equals("null", StringComparison.OrdinalIgnoreCase);
                if (!isNullRes
                    && knownResourceNames is not null
                    && resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                    && !IsPbBuiltinTextureResource(resName)
                    && !knownResourceNames.Contains(resName))
                {
                    continue;
                }
                var slot = Dx11IniSyntax.ResolveTextureSlot(kind, slotMap);
                if (!isNullRes)
                {
                    referencedResources.Add(resName);
                }
                if (useSharedCoreFallbackResources && TryMapSemanticToPbSlotResource(kind, out var pbSlotRes))
                {
                    sb.AppendLine(isNullRes ? $"{indent}{pbSlotRes} = null" : $"{indent}{pbSlotRes} = ref {resName}");
                    hasPendingPbSlots = true;
                    continue;
                }
                if (useFaceOutlineRouting && slot.Equals("ps-t3", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"{indent}if ps == 3");
                    sb.AppendLine($"{indent}    ps-t3 = {resName}");
                    sb.AppendLine($"{indent}elif ps == 4");
                    sb.AppendLine($"{indent}    ps-t2 = {resName}");
                    sb.AppendLine($"{indent}endif");
                }
                else if (is3dDrawSection)
                {
                    sb.AppendLine($"{indent}if ps != 2");
                    sb.AppendLine($"{indent}    {slot} = {resName}");
                    sb.AppendLine($"{indent}endif");
                }
                else
                {
                    sb.AppendLine($"{indent}{slot} = {resName}");
                }
                continue;
            }

            // Drop non-standard DX11 Resource\ZZMI\* helper slots (e.g. StockingMap, faguang) not supported in DX12.
            if (Regex.IsMatch(trimmed, @"^Resource\\ZZMI\\", RegexOptions.IgnoreCase))
            {
                continue;
            }

            // Translate XXMI v1.8.8 filter-based dynamic texture slot bindings:
            //   `ps-t[FilterDracaeneBodyADiffuse] = ref ResourceBody.Fair`
            // -> `Resource\PB\Diffuse = ref ResourceBody.Fair` (with CommandList\PB\SetTextures flush) or ps-t3..7 fallback.
            var psFilterMatch = Dx11IniSyntax.PsFilterSlotRegex.Match(rawLine);
            if (psFilterMatch.Success)
            {
                var indent = psFilterMatch.Groups[1].Value;
                var filterName = psFilterMatch.Groups[2].Value.Trim();
                if (!Dx11IniSyntax.TryInferSemanticFromFilterName(filterName, out var semanticKind))
                {
                    continue;
                }
                var resName = MapZzmiBuiltinResource(psFilterMatch.Groups[3].Value.Trim(), useSharedCoreFallbackResources);
                var isNullRes = resName.Equals("null", StringComparison.OrdinalIgnoreCase);
                if (!isNullRes
                    && knownResourceNames is not null
                    && resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                    && !IsPbBuiltinTextureResource(resName)
                    && !knownResourceNames.Contains(resName))
                {
                    continue;
                }
                var slot = Dx11IniSyntax.ResolveTextureSlot(semanticKind, slotMap);
                if (!isNullRes)
                {
                    referencedResources.Add(resName);
                }
                if (useSharedCoreFallbackResources && TryMapSemanticToPbSlotResource(semanticKind, out var pbSlotRes))
                {
                    sb.AppendLine(isNullRes ? $"{indent}{pbSlotRes} = null" : $"{indent}{pbSlotRes} = ref {resName}");
                    hasPendingPbSlots = true;
                    continue;
                }
                if (useFaceOutlineRouting && slot.Equals("ps-t3", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"{indent}if ps == 3");
                    sb.AppendLine($"{indent}    ps-t3 = {resName}");
                    sb.AppendLine($"{indent}elif ps == 4");
                    sb.AppendLine($"{indent}    ps-t2 = {resName}");
                    sb.AppendLine($"{indent}endif");
                }
                else if (is3dDrawSection)
                {
                    sb.AppendLine($"{indent}if ps != 2");
                    sb.AppendLine($"{indent}    {slot} = {resName}");
                    sb.AppendLine($"{indent}endif");
                }
                else
                {
                    sb.AppendLine($"{indent}{slot} = {resName}");
                }
                continue;
            }

            // Capture direct ps-tN / this resource bindings.
            var psMatch = Regex.Match(trimmed, @"^(?:(pre|post)[ \t]+)?ps-t(\d+)\s*=\s*(?:ref\s+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (psMatch.Success)
            {
                var phasePrefix = psMatch.Groups[1].Success ? psMatch.Groups[1].Value + " " : string.Empty;
                var slotNum = int.Parse(psMatch.Groups[2].Value);
                if (is3dDrawSection && slotNum >= 16 && slotNum < 50)
                {
                    // Drop undeclared DX11 RabbitFX / external FX high texture slots (ps-t16..ps-t49) on 3D character draws so fast ModDrawSrvDirect batching never falls back to slow ModDrawSrvLegacy.
                    continue;
                }

                var rawResName = psMatch.Groups[3].Value.Trim();
                var resName = MapZzmiBuiltinResource(rawResName, useSharedCoreFallbackResources);
                var effectiveTrimmed = !resName.Equals(rawResName, StringComparison.Ordinal)
                    ? $"{phasePrefix}ps-t{slotNum} = {resName}"
                    : trimmed;
                if (slotNum >= 50 && uiSavedSlotResources is not null && uiSavedSlotResources.Contains(resName))
                {
                    var uiIndent = Regex.Match(rawLine, @"^[ \t]*").Value;
                    sb.AppendLine($"{uiIndent}{phasePrefix}ps-t{slotNum} = null");
                    continue;
                }

                if (resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    if (knownResourceNames is not null
                        && !IsPbBuiltinTextureResource(resName)
                        && !knownResourceNames.Contains(resName))
                    {
                        continue;
                    }
                    referencedResources.Add(resName);
                }

                if (is3dDrawSection && slotNum is >= 3 and <= 7)
                {
                    var indent = rawLine[..rawLine.IndexOf("ps-t", StringComparison.OrdinalIgnoreCase)];
                    var isNullPsRes = resName.Equals("null", StringComparison.OrdinalIgnoreCase);
                    if (useSharedCoreFallbackResources
                        && string.IsNullOrEmpty(phasePrefix)
                        && TryMapPsSlotNumToPbResource(slotNum, out var pbSlotRes))
                    {
                        sb.AppendLine(isNullPsRes ? $"{indent}{pbSlotRes} = null" : $"{indent}{pbSlotRes} = ref {resName}");
                        hasPendingPbSlots = true;
                    }
                    else
                    {
                        sb.AppendLine($"{indent}if ps != 2");
                        sb.AppendLine($"{indent}    {effectiveTrimmed}");
                        sb.AppendLine($"{indent}endif");
                    }
                }
                else if (is3dDrawSection && slotNum is >= 8 and <= 15)
                {
                    // Preserve real ZZZ character shader auxiliary slots (e.g. Ye Shunguang ps-t9/ps-t11/ps-t13 glow/marking masks),
                    // guarded by `ps != 2 && ps-tN->width > 0` so outline/shadow/non-matching shaders never bind undeclared slots.
                    var indent = rawLine[..rawLine.IndexOf("ps-t", StringComparison.OrdinalIgnoreCase)];
                    sb.AppendLine($"{indent}if ps != 2 && ps-t{slotNum}->width > 0");
                    sb.AppendLine($"{indent}    {effectiveTrimmed}");
                    sb.AppendLine($"{indent}endif");
                }
                else
                {
                    sb.AppendLine(!resName.Equals(rawResName, StringComparison.Ordinal)
                        ? $"{Regex.Match(rawLine, @"^[ \t]*").Value}{effectiveTrimmed}"
                        : rawLine.TrimEnd());
                }
                continue;
            }

            // Remap drawindexed if packed (per-line remap takes priority for cross-part / sequential multi-IB merges).
            if (lineDrawRemap is not null && lineDrawRemap.TryGetValue(lineIdx, out var directLineMapped))
            {
                var drawPos = rawLine.IndexOf("drawindexed", StringComparison.OrdinalIgnoreCase);
                if (drawPos >= 0)
                {
                    var indent = rawLine[..drawPos];
                    FlushPendingPbSlots(indent);
                    EmitDrawIndexedOrRfx(indent, directLineMapped.Count, directLineMapped.Start, directLineMapped.Base);
                    continue;
                }
            }
            var dm = Dx11IniSyntax.DrawIndexedRegex.Match(rawLine);
            if (dm.Success)
            {
                var drawIndent = rawLine[..rawLine.IndexOf("drawindexed", StringComparison.OrdinalIgnoreCase)];
                FlushPendingPbSlots(drawIndent);
                var parsedTriplet = (Count: int.Parse(dm.Groups[1].Value), Start: int.Parse(dm.Groups[2].Value), Base: int.Parse(dm.Groups[3].Value));
                if (drawRemap is not null && drawRemap.TryGetValue(parsedTriplet, out var mapped))
                {
                    EmitDrawIndexedOrRfx(drawIndent, mapped.Count, mapped.Start, mapped.Base);
                    continue;
                }
                if (routeRfx)
                {
                    EmitDrawIndexedOrRfx(drawIndent, parsedTriplet.Count, parsedTriplet.Start, parsedTriplet.Base);
                    continue;
                }
            }
            else if (Regex.IsMatch(trimmed, @"^drawindexed\s*=\s*auto\b", RegexOptions.IgnoreCase))
            {
                var drawIndent = rawLine[..rawLine.IndexOf("drawindexed", StringComparison.OrdinalIgnoreCase)];
                FlushPendingPbSlots(drawIndent);
                if (routeRfx)
                {
                    EmitDrawIndexedOrRfx(drawIndent);
                    continue;
                }
            }
            else if (Regex.IsMatch(trimmed, @"^drawindexed\s*=\s*(?:,|[^0-9a-zA-Z_$])", RegexOptions.IgnoreCase))
            {
                // Drop malformed empty-argument drawindexed lines (e.g. `drawindexed = , , 0`) from broken mod templates.
                continue;
            }

            // Drop bare decorative separator lines missing a leading `;` (e.g. `Ears----------`, `Hands----------`).
            if (!trimmed.Contains('=')
                && !Regex.IsMatch(trimmed, @"^(?:if|elif|else|endif|local|global)\b", RegexOptions.IgnoreCase)
                && Regex.IsMatch(trimmed, @"[-_*]{3,}"))
            {
                continue;
            }

            // If a compute SRV binding `cs-tN = ResourceFoo` references a resource whose file was omitted from the archive, bind `cs-tN = null` so D3D12 binds a safe NullView SRV instead of aborting the dispatch.
            var csSrvMatch = Regex.Match(rawLine, @"^([ \t]*cs-t\d+[ \t]*=[ \t]*)(?:ref[ \t]+|copy[ \t]+)?(Resource[^\s;]+)", RegexOptions.IgnoreCase);
            if (csSrvMatch.Success)
            {
                var csResName = csSrvMatch.Groups[2].Value.Trim();
                if (knownResourceNames is not null && !knownResourceNames.Contains(csResName))
                {
                    sb.AppendLine($"{csSrvMatch.Groups[1].Value}null");
                    continue;
                }
            }

            // Track any Resource* reference in arbitrary lines (e.g., ps-t0 / cs-t0 / x = ref Resource...).
            foreach (Match rm in Regex.Matches(trimmed, @"\b(Resource[A-Za-z0-9_.-]+)\b"))
            {
                referencedResources.Add(rm.Groups[1].Value);
            }

            var emittedLine = rawLine.TrimEnd();
            if (useSharedCoreFallbackResources && emittedLine.Contains(@"Resource\TTL\", StringComparison.OrdinalIgnoreCase))
            {
                emittedLine = Regex.Replace(emittedLine, @"Resource\\TTL\\TransparencyTex\b", Dx12ModService.SharedTtlMaskTexResourceName, RegexOptions.IgnoreCase);
                emittedLine = Regex.Replace(emittedLine, @"Resource\\TTL\\CutoutTex\b", Dx12ModService.SharedTtlCutoutTexResourceName, RegexOptions.IgnoreCase);
            }
            sb.AppendLine(emittedLine);
        }
        FlushPendingConditionalAutoDraw();
        if (is3dDrawSection)
        {
            FlushPendingPbSlots(string.Empty);
        }
        return OptimizeTranslatedDrawBody(ExpandCompoundBooleanIfBlocks(sb.ToString().TrimEnd()));
    }

    /// <summary>
    /// Post-translation peephole pass for draw override bodies:
    /// 1. Drops empty <c>if / elif / else / endif</c> blocks containing zero executable statements.
    /// 2. Coalesces consecutive single-branch <c>if &lt;cond&gt; ... endif</c> blocks with identical conditions
    ///    when the first block cannot mutate any variable or resource property tested by <c>&lt;cond&gt;</c>.
    /// 3. Merges adjacent contiguous triangle-list <c>drawindexed</c> and <c>CommandList\PB\RFXDraw</c> calls
    ///    when <c>baseVertex</c> matches and <c>start1 + count1 == start2</c>.
    /// </summary>
    internal static string OptimizeTranslatedDrawBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return body;
        }

        const string rfxPrefix = "\u0001RFX:";
        const string drawPrefix = "\u0001DRAW:";

        static bool TryParseToken(string line, string prefix, out string indent, out int count, out int start, out int baseVert)
        {
            indent = string.Empty;
            count = 0;
            start = 0;
            baseVert = 0;
            var idx = line.IndexOf(prefix, StringComparison.Ordinal);
            if (idx < 0) return false;
            indent = line[..idx];
            var parts = line[(idx + prefix.Length)..].Split(':');
            return parts.Length == 3
                && int.TryParse(parts[0], out count)
                && int.TryParse(parts[1], out start)
                && int.TryParse(parts[2], out baseVert);
        }

        static bool TryExtractAssignmentRhs(string trimmedLine, string expectedLhs, out int intVal)
        {
            intVal = 0;
            if (!trimmedLine.StartsWith(expectedLhs, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            var rest = trimmedLine[expectedLhs.Length..].TrimStart();
            if (!rest.StartsWith('=')) return false;
            return int.TryParse(rest[1..].Trim(), out intVal);
        }

        var rawLines = body.Split(["\r\n", "\n"], StringSplitOptions.None)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        var cur = new List<string>(rawLines.Count);
        for (var idx = 0; idx < rawLines.Count; idx++)
        {
            var line = rawLines[idx];
            var trimmed = line.Trim();

            if (idx + 2 < rawLines.Count
                && TryExtractAssignmentRhs(trimmed, Dx12ModService.SharedRfxCountVarName, out var rCount)
                && rCount >= 0
                && TryExtractAssignmentRhs(rawLines[idx + 1].Trim(), Dx12ModService.SharedRfxStartVarName, out var rStart)
                && rStart >= 0)
            {
                var cursor = idx + 2;
                var rBase = 0;
                var validRfx = true;
                if (cursor < rawLines.Count
                    && rawLines[cursor].Trim().StartsWith(Dx12ModService.SharedRfxBaseVarName, StringComparison.OrdinalIgnoreCase))
                {
                    if (TryExtractAssignmentRhs(rawLines[cursor].Trim(), Dx12ModService.SharedRfxBaseVarName, out var parsedBase))
                    {
                        rBase = parsedBase;
                        cursor++;
                    }
                    else
                    {
                        validRfx = false;
                    }
                }
                if (validRfx
                    && cursor < rawLines.Count
                    && rawLines[cursor].Trim().StartsWith(Dx12ModService.SharedRfxAutoVarName, StringComparison.OrdinalIgnoreCase))
                {
                    if (TryExtractAssignmentRhs(rawLines[cursor].Trim(), Dx12ModService.SharedRfxAutoVarName, out var parsedAuto)
                        && parsedAuto == 0)
                    {
                        cursor++;
                    }
                    else
                    {
                        validRfx = false;
                    }
                }
                if (validRfx
                    && cursor < rawLines.Count
                    && Regex.IsMatch(rawLines[cursor].Trim(), @"^run[ \t]*=[ \t]*CommandList\\PB\\RFXDraw$", RegexOptions.IgnoreCase))
                {
                    var indent = Regex.Match(line, @"^[ \t]*").Value;
                    cur.Add($"{indent}{rfxPrefix}{rCount}:{rStart}:{rBase}");
                    idx = cursor;
                    continue;
                }
            }

            var dm = Dx11IniSyntax.DrawIndexedRegex.Match(line);
            if (dm.Success
                && trimmed.StartsWith("drawindexed", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(dm.Groups[1].Value, out var dCount) && dCount >= 0
                && int.TryParse(dm.Groups[2].Value, out var dStart) && dStart >= 0
                && int.TryParse(dm.Groups[3].Value, out var dBase))
            {
                var indent = line[..line.IndexOf("drawindexed", StringComparison.OrdinalIgnoreCase)];
                cur.Add($"{indent}{drawPrefix}{dCount}:{dStart}:{dBase}");
                continue;
            }

            cur.Add(line);
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            var next = new List<string>(cur.Count);
            var i = 0;
            while (i < cur.Count)
            {
                var line = cur[i];
                var ifMatch = Regex.Match(line, @"^([ \t]*)if[ \t]+(.+?)[ \t]*$", RegexOptions.IgnoreCase);
                if (ifMatch.Success)
                {
                    var cond1 = ifMatch.Groups[2].Value.Trim();
                    var depth = 1;
                    var j = i + 1;
                    var hasExecStmt = false;
                    var hasTopElse = false;
                    while (j < cur.Count && depth > 0)
                    {
                        var tj = cur[j].Trim();
                        if (Regex.IsMatch(tj, @"^if\b", RegexOptions.IgnoreCase))
                        {
                            depth++;
                        }
                        else if (Regex.IsMatch(tj, @"^endif\b", RegexOptions.IgnoreCase))
                        {
                            depth--;
                        }
                        else if (depth == 1 && Regex.IsMatch(tj, @"^(?:elif|else\s+if|else)\b", RegexOptions.IgnoreCase))
                        {
                            hasTopElse = true;
                        }
                        else if (!tj.StartsWith(';'))
                        {
                            hasExecStmt = true;
                        }
                        j++;
                    }

                    if (depth == 0 && !hasExecStmt)
                    {
                        i = j;
                        changed = true;
                        continue;
                    }

                    if (depth == 0 && !hasTopElse && !cond1.Contains("->", StringComparison.Ordinal) && j < cur.Count)
                    {
                        var ifMatch2 = Regex.Match(cur[j], @"^([ \t]*)if[ \t]+(.+?)[ \t]*$", RegexOptions.IgnoreCase);
                        if (ifMatch2.Success && string.Equals(cond1, ifMatch2.Groups[2].Value.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            var depth2 = 1;
                            var k = j + 1;
                            var hasTopElse2 = false;
                            while (k < cur.Count && depth2 > 0)
                            {
                                var tk = cur[k].Trim();
                                if (Regex.IsMatch(tk, @"^if\b", RegexOptions.IgnoreCase))
                                {
                                    depth2++;
                                }
                                else if (Regex.IsMatch(tk, @"^endif\b", RegexOptions.IgnoreCase))
                                {
                                    depth2--;
                                }
                                else if (depth2 == 1 && Regex.IsMatch(tk, @"^(?:elif|else\s+if|else)\b", RegexOptions.IgnoreCase))
                                {
                                    hasTopElse2 = true;
                                }
                                k++;
                            }

                            if (depth2 == 0 && !hasTopElse2)
                            {
                                var body1Safe = true;
                                for (var bIdx = i + 1; bIdx < j - 1; bIdx++)
                                {
                                    var tb = cur[bIdx].Trim();
                                    if (tb.Contains('\u0001')) continue;
                                    if (Regex.IsMatch(tb, @"^(?:local[ \t]+)?\$", RegexOptions.IgnoreCase))
                                    {
                                        body1Safe = false;
                                        break;
                                    }
                                    var rm = Regex.Match(tb, @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.IgnoreCase);
                                    if (rm.Success)
                                    {
                                        var target = rm.Groups[1].Value.Trim();
                                        if (!target.Equals(Dx12ModService.SharedSetTexturesCommandListName, StringComparison.OrdinalIgnoreCase)
                                            && !target.Equals(Dx12ModService.SharedRfxDrawCommandListName, StringComparison.OrdinalIgnoreCase))
                                        {
                                            body1Safe = false;
                                            break;
                                        }
                                    }
                                }

                                if (body1Safe)
                                {
                                    next.Add(cur[i]);
                                    for (var bIdx = i + 1; bIdx < j - 1; bIdx++) next.Add(cur[bIdx]);
                                    for (var bIdx = j + 1; bIdx < k - 1; bIdx++) next.Add(cur[bIdx]);
                                    next.Add(cur[j - 1]);
                                    i = k;
                                    changed = true;
                                    continue;
                                }
                            }
                        }
                    }
                }

                if (i + 1 < cur.Count
                    && TryParseToken(line, rfxPrefix, out var rIndent1, out var rc1, out var rs1, out var rb1)
                    && TryParseToken(cur[i + 1], rfxPrefix, out _, out var rc2, out var rs2, out var rb2))
                {
                    if (rc1 == 0)
                    {
                        next.Add($"{rIndent1}{rfxPrefix}{rc2}:{rs2}:{rb2}");
                        i += 2;
                        changed = true;
                        continue;
                    }
                    if (rc2 == 0)
                    {
                        next.Add(line);
                        i += 2;
                        changed = true;
                        continue;
                    }
                    if (rb1 == rb2 && rs1 + rc1 == rs2 && rc1 % 3 == 0 && rc2 % 3 == 0 && rs1 % 3 == 0)
                    {
                        next.Add($"{rIndent1}{rfxPrefix}{rc1 + rc2}:{rs1}:{rb1}");
                        i += 2;
                        changed = true;
                        continue;
                    }
                }

                if (i + 1 < cur.Count
                    && TryParseToken(line, drawPrefix, out var dIndent1, out var dc1, out var ds1, out var db1)
                    && TryParseToken(cur[i + 1], drawPrefix, out _, out var dc2, out var ds2, out var db2))
                {
                    if (dc1 == 0)
                    {
                        next.Add($"{dIndent1}{drawPrefix}{dc2}:{ds2}:{db2}");
                        i += 2;
                        changed = true;
                        continue;
                    }
                    if (dc2 == 0)
                    {
                        next.Add(line);
                        i += 2;
                        changed = true;
                        continue;
                    }
                    if (db1 == db2 && ds1 + dc1 == ds2 && dc1 % 3 == 0 && dc2 % 3 == 0 && ds1 % 3 == 0)
                    {
                        next.Add($"{dIndent1}{drawPrefix}{dc1 + dc2}:{ds1}:{db1}");
                        i += 2;
                        changed = true;
                        continue;
                    }
                }

                next.Add(line);
                i++;
            }
            cur = next;
        }

        var expanded = new List<string>(cur.Count * 2);
        foreach (var item in cur)
        {
            if (TryParseToken(item, rfxPrefix, out var rIndent, out var rc, out var rs, out var rb))
            {
                if (rc <= 0) continue;
                expanded.Add($"{rIndent}{Dx12ModService.SharedRfxCountVarName} = {rc}");
                expanded.Add($"{rIndent}{Dx12ModService.SharedRfxStartVarName} = {rs}");
                if (rb != 0)
                {
                    expanded.Add($"{rIndent}{Dx12ModService.SharedRfxBaseVarName} = {rb}");
                }
                expanded.Add($"{rIndent}run = {Dx12ModService.SharedRfxDrawCommandListName}");
            }
            else if (TryParseToken(item, drawPrefix, out var dIndent, out var dc, out var ds, out var db))
            {
                if (dc <= 0) continue;
                expanded.Add($"{dIndent}drawindexed = {dc}, {ds}, {db}");
            }
            else
            {
                expanded.Add(item);
            }
        }

        return string.Join(Environment.NewLine, expanded);
    }

    /// <summary>
    /// Expands standalone <c>if &lt;cond&gt; ... endif</c> blocks whose boolean condition contains parentheses
    /// or mixed <c>&amp;&amp;</c> / <c>||</c> operators into parenthesis-free, pure-conjunction <c>if / elif / endif</c>
    /// branches in Disjunctive Normal Form (DNF). This guarantees identical evaluation semantics between DX11 3DMigoto
    /// and DX12 runtime evaluators regardless of operator precedence or parenthesized-grouping quirks, while executing
    /// the body at most once.
    /// </summary>
    internal static string ExpandCompoundBooleanIfBlocks(string body)
    {
        if (string.IsNullOrEmpty(body)
            || (!body.Contains("&&", StringComparison.Ordinal) && !body.Contains("||", StringComparison.Ordinal)))
        {
            return body;
        }

        var lines = body.Split(["\r\n", "\n"], StringSplitOptions.None);
        var output = new List<string>(lines.Length);

        var i = 0;
        while (i < lines.Length)
        {
            var rawLine = lines[i];
            var m = Regex.Match(rawLine, @"^([ \t]*)if[ \t]+(.+?)[ \t]*$", RegexOptions.IgnoreCase);
            if (!m.Success)
            {
                output.Add(rawLine);
                i++;
                continue;
            }

            var indent = m.Groups[1].Value;
            var cond = m.Groups[2].Value.Trim();
            var hasParen = cond.Contains('(') && cond.Contains(')');
            var hasMixed = cond.Contains("&&", StringComparison.Ordinal) && cond.Contains("||", StringComparison.Ordinal);

            if (!hasParen && !hasMixed)
            {
                output.Add(rawLine);
                i++;
                continue;
            }

            // Find matching endif at depth 0; bail out if this if-block has top-level elif/else.
            var depth = 0;
            var endIdx = -1;
            var hasTopLevelBranch = false;
            for (var j = i + 1; j < lines.Length; j++)
            {
                var t = lines[j].Trim();
                if (Regex.IsMatch(t, @"^if\b", RegexOptions.IgnoreCase))
                {
                    depth++;
                }
                else if (Regex.IsMatch(t, @"^endif\b", RegexOptions.IgnoreCase))
                {
                    if (depth == 0)
                    {
                        endIdx = j;
                        break;
                    }
                    depth--;
                }
                else if (depth == 0 && Regex.IsMatch(t, @"^(?:elif|else\s+if|else)\b", RegexOptions.IgnoreCase))
                {
                    hasTopLevelBranch = true;
                }
            }

            if (endIdx < 0 || hasTopLevelBranch)
            {
                output.Add(rawLine);
                i++;
                continue;
            }

            var dnf = TryParseBooleanConditionToDnf(cond);
            if (dnf is null || dnf.Count == 0 || dnf.Count > 16)
            {
                output.Add(rawLine);
                i++;
                continue;
            }

            var innerBody = string.Join("\n", lines[(i + 1)..endIdx]);
            var expandedInner = ExpandCompoundBooleanIfBlocks(innerBody);
            var innerLines = expandedInner.Split(["\r\n", "\n"], StringSplitOptions.None);

            for (var ci = 0; ci < dnf.Count; ci++)
            {
                var kw = ci == 0 ? "if" : "elif";
                output.Add($"{indent}{kw} {string.Join(" && ", dnf[ci])}");
                output.AddRange(innerLines);
            }
            output.Add($"{indent}endif");
            i = endIdx + 1;
        }

        return string.Join("\n", output);
    }

    private static List<List<string>>? TryParseBooleanConditionToDnf(string expr)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < expr.Length)
        {
            if (char.IsWhiteSpace(expr[i])) { i++; continue; }
            if (i + 1 < expr.Length && ((expr[i] == '&' && expr[i + 1] == '&') || (expr[i] == '|' && expr[i + 1] == '|')))
            {
                tokens.Add(expr.Substring(i, 2));
                i += 2;
                continue;
            }
            if (expr[i] is '(' or ')')
            {
                tokens.Add(expr[i].ToString());
                i++;
                continue;
            }
            var start = i;
            while (i < expr.Length)
            {
                if (expr[i] is '(' or ')') break;
                if (i + 1 < expr.Length && ((expr[i] == '&' && expr[i + 1] == '&') || (expr[i] == '|' && expr[i + 1] == '|'))) break;
                i++;
            }
            var atom = expr[start..i].Trim();
            if (atom.Length > 0)
            {
                // Bail out on unary negation `!(...)` or function calls `foo(...)`
                if (atom.EndsWith('!') || (i < expr.Length && expr[i] == '(' && Regex.IsMatch(atom, @"[A-Za-z0-9_]$")))
                {
                    return null;
                }
                tokens.Add(atom);
            }
        }

        if (tokens.Count == 0) return null;

        var pos = 0;

        List<List<string>>? ParseOr()
        {
            var left = ParseAnd();
            if (left is null) return null;
            while (pos < tokens.Count && tokens[pos] == "||")
            {
                pos++;
                var right = ParseAnd();
                if (right is null) return null;
                left.AddRange(right);
                if (left.Count > 32) return null;
            }
            return left;
        }

        List<List<string>>? ParseAnd()
        {
            var left = ParsePrimary();
            if (left is null) return null;
            while (pos < tokens.Count && tokens[pos] == "&&")
            {
                pos++;
                var right = ParsePrimary();
                if (right is null) return null;
                var combined = new List<List<string>>(left.Count * right.Count);
                foreach (var lc in left)
                {
                    foreach (var rc in right)
                    {
                        var merged = new List<string>(lc.Count + rc.Count);
                        merged.AddRange(lc);
                        foreach (var rAtom in rc)
                        {
                            if (!merged.Contains(rAtom, StringComparer.OrdinalIgnoreCase))
                            {
                                merged.Add(rAtom);
                            }
                        }
                        combined.Add(merged);
                        if (combined.Count > 32) return null;
                    }
                }
                left = combined;
            }
            return left;
        }

        List<List<string>>? ParsePrimary()
        {
            if (pos >= tokens.Count) return null;
            if (tokens[pos] == "(")
            {
                pos++;
                var inner = ParseOr();
                if (inner is null || pos >= tokens.Count || tokens[pos] != ")") return null;
                pos++;
                return inner;
            }
            if (tokens[pos] is ")" or "&&" or "||") return null;
            var atom = tokens[pos++];
            return [[atom]];
        }

        var result = ParseOr();
        if (result is null || pos != tokens.Count) return null;

        // Deduplicate identical conjunction clauses while preserving order.
        var deduped = new List<List<string>>(result.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var clause in result)
        {
            var key = string.Join(" && ", clause);
            if (seen.Add(key))
            {
                deduped.Add(clause);
            }
        }
        return deduped;
    }

    public static string TranslateSiblingTextureBody(
        string body,
        string slotKind,
        Dictionary<string, string>? slotMap,
        HashSet<string> referencedResources,
        HashSet<string>? knownResourceNames = null,
        bool useSharedCoreFallbackResources = false)
    {
        var slot = Dx11IniSyntax.ResolveTextureSlot(slotKind, slotMap);
        var pbSlotRes = string.Empty;
        var usePbSlot = useSharedCoreFallbackResources && TryMapSemanticToPbSlotResource(slotKind, out pbSlotRes);
        var sb = new StringBuilder();
        foreach (var rawLine in body.Split(['\r', '\n']))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;
            if (Regex.IsMatch(trimmed, @"^(?:hash|match_priority|filter_index|handling)\s*=", RegexOptions.IgnoreCase)) continue;

            var thisMatch = Regex.Match(rawLine, @"^([ \t]*)this[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (thisMatch.Success)
            {
                var resName = thisMatch.Groups[2].Value.Trim();
                if (resName.Equals("null", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine(usePbSlot
                        ? $"{thisMatch.Groups[1].Value}{pbSlotRes} = null"
                        : $"{thisMatch.Groups[1].Value}{slot} = null");
                    continue;
                }
                if (knownResourceNames is not null
                    && resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                    && !knownResourceNames.Contains(resName))
                {
                    continue;
                }
                referencedResources.Add(resName);
                sb.AppendLine(usePbSlot
                    ? $"{thisMatch.Groups[1].Value}{pbSlotRes} = ref {resName}"
                    : $"{thisMatch.Groups[1].Value}{slot} = {resName}");
                continue;
            }

            var psMatch = Regex.Match(trimmed, @"^ps-t(\d+)\s*=\s*(?:ref\s+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (psMatch.Success)
            {
                var slotNum = int.Parse(psMatch.Groups[1].Value);
                var resName = psMatch.Groups[2].Value.Trim();
                if (resName.Equals("null", StringComparison.OrdinalIgnoreCase))
                {
                    if (useSharedCoreFallbackResources && TryMapPsSlotNumToPbResource(slotNum, out var psPbNullSlot))
                    {
                        var indent = rawLine[..rawLine.IndexOf("ps-t", StringComparison.OrdinalIgnoreCase)];
                        sb.AppendLine($"{indent}{psPbNullSlot} = null");
                    }
                    else
                    {
                        sb.AppendLine(rawLine.TrimEnd());
                    }
                    continue;
                }
                if (resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    if (knownResourceNames is not null && !knownResourceNames.Contains(resName)) continue;
                    referencedResources.Add(resName);
                }
                if (useSharedCoreFallbackResources && TryMapPsSlotNumToPbResource(slotNum, out var psPbSlot))
                {
                    var indent = rawLine[..rawLine.IndexOf("ps-t", StringComparison.OrdinalIgnoreCase)];
                    sb.AppendLine($"{indent}{psPbSlot} = ref {resName}");
                }
                else
                {
                    sb.AppendLine(rawLine.TrimEnd());
                }
                continue;
            }

            if (Regex.IsMatch(trimmed, @"^(?:if|elif|else|endif)\b", RegexOptions.IgnoreCase))
            {
                sb.AppendLine(rawLine.TrimEnd());
            }
        }
        return Dx11IniSyntax.SanitizeUnbalancedControlFlow(sb.ToString());
    }

    public static string TranslatePureTextureBody(
        string body,
        Dictionary<string, string>? slotMap,
        HashSet<string> referencedResources,
        HashSet<string>? knownResourceNames = null,
        string? targetSlotOverride = null,
        HashSet<string>? strippedSections = null,
        bool useSharedCoreFallbackResources = false)
    {
        var sb = new StringBuilder();
        foreach (var rawLine in body.Split(['\r', '\n']))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;
            if (Regex.IsMatch(trimmed, @"^(?:hash|match_priority|match_first_index|match_index_count|filter_index|checktextureoverride)\s*=", RegexOptions.IgnoreCase)) continue;
            if (ExternalLibraryAdapter.ShouldDropExternalStatementLine(trimmed, rawLine, preserveStandardRabbitFxPbrSlots: true)) continue;

            var runMatch = Regex.Match(trimmed, @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.IgnoreCase);
            if (runMatch.Success && strippedSections is not null && strippedSections.Contains(runMatch.Groups[1].Value.Trim()))
            {
                continue;
            }

            var thisMatch = Regex.Match(rawLine, @"^([ \t]*)this[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (thisMatch.Success)
            {
                var resName = thisMatch.Groups[2].Value.Trim();
                var semanticKind = string.IsNullOrWhiteSpace(targetSlotOverride) ? "Diffuse" : targetSlotOverride;
                if (resName.Equals("null", StringComparison.OrdinalIgnoreCase))
                {
                    var slot = Dx11IniSyntax.ResolveTextureSlot(semanticKind, slotMap);
                    sb.AppendLine($"{thisMatch.Groups[1].Value}{slot} = null");
                    continue;
                }
                if (knownResourceNames is not null
                    && resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                    && !knownResourceNames.Contains(resName))
                {
                    continue;
                }
                referencedResources.Add(resName);
                if (useSharedCoreFallbackResources && TryMapSemanticToPbSlotResource(semanticKind, out var pbSlotRes))
                {
                    sb.AppendLine($"{thisMatch.Groups[1].Value}{pbSlotRes} = ref {resName}");
                }
                else
                {
                    var slot = Dx11IniSyntax.ResolveTextureSlot(semanticKind, slotMap);
                    sb.AppendLine($"{thisMatch.Groups[1].Value}{slot} = {resName}");
                }
                continue;
            }

            var zzmi = Dx11IniSyntax.ZzmiSlotRegex.Match(rawLine);
            if (zzmi.Success)
            {
                var resName = MapZzmiBuiltinResource(zzmi.Groups[3].Value.Trim(), useSharedCoreFallbackResources);
                if (resName.Equals("null", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"{zzmi.Groups[1].Value}{Dx11IniSyntax.ResolveTextureSlot(zzmi.Groups[2].Value, slotMap)} = null");
                    continue;
                }
                if (knownResourceNames is not null
                    && resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                    && !IsPbBuiltinTextureResource(resName)
                    && !knownResourceNames.Contains(resName))
                {
                    continue;
                }
                referencedResources.Add(resName);
                if (useSharedCoreFallbackResources && TryMapSemanticToPbSlotResource(zzmi.Groups[2].Value, out var pbSlotRes))
                {
                    sb.AppendLine($"{zzmi.Groups[1].Value}{pbSlotRes} = ref {resName}");
                }
                else
                {
                    sb.AppendLine($"{zzmi.Groups[1].Value}{Dx11IniSyntax.ResolveTextureSlot(zzmi.Groups[2].Value, slotMap)} = {resName}");
                }
                continue;
            }

            if (Regex.IsMatch(trimmed, @"^Resource\\ZZMI\\", RegexOptions.IgnoreCase))
            {
                continue;
            }

            var psMatch = Regex.Match(trimmed, @"^ps-t(\d+)\s*=\s*(?:ref\s+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (psMatch.Success)
            {
                var slotNum = int.Parse(psMatch.Groups[1].Value);
                var psRes = MapZzmiBuiltinResource(psMatch.Groups[2].Value.Trim(), useSharedCoreFallbackResources);
                if (psRes.Equals("null", StringComparison.OrdinalIgnoreCase))
                {
                    var indent = rawLine[..rawLine.IndexOf("ps-t", StringComparison.OrdinalIgnoreCase)];
                    sb.AppendLine($"{indent}ps-t{slotNum} = null");
                    continue;
                }
                if (psRes.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    if (knownResourceNames is not null
                        && !IsPbBuiltinTextureResource(psRes)
                        && !knownResourceNames.Contains(psRes))
                    {
                        continue;
                    }
                    referencedResources.Add(psRes);
                }
                if (useSharedCoreFallbackResources && TryMapPsSlotNumToPbResource(slotNum, out var psPbSlot))
                {
                    var indent = rawLine[..rawLine.IndexOf("ps-t", StringComparison.OrdinalIgnoreCase)];
                    sb.AppendLine($"{indent}{psPbSlot} = ref {psRes}");
                    continue;
                }
            }

            sb.AppendLine(rawLine.TrimEnd());
        }
        return Dx11IniSyntax.SanitizeUnbalancedControlFlow(sb.ToString().TrimEnd());
    }

    public static (List<string> PresentLines, List<string> DeferredPreSkinComputeLines) PartitionPresentBodies(
        List<string> rawPresentBodies,
        HashSet<string> strippedSections,
        Dictionary<string, ShapeKeyPipeline> shapePipes,
        HashSet<string> computeCommandLists,
        HashSet<string>? uiSavedSlotResources = null)
    {
        var presentOut = new List<string>();
        var deferredOut = new List<string>();

        foreach (var body in rawPresentBodies)
        {
            var currentBlock = new List<string>();
            var depth = 0;

            void FlushBlock()
            {
                if (currentBlock.Count == 0) return;
                var callsCompute = currentBlock.Any(l =>
                {
                    var rm = Regex.Match(l, @"^(?:pre[ \t]+|post[ \t]+)?run\s*=\s*([^\s;]+)", RegexOptions.IgnoreCase);
                    return rm.Success && computeCommandLists.Contains(rm.Groups[1].Value.Trim());
                });
                var callsNonCompute = currentBlock.Any(l =>
                {
                    var rm = Regex.Match(l, @"^(?:pre[ \t]+|post[ \t]+)?run\s*=\s*([^\s;]+)", RegexOptions.IgnoreCase);
                    if (!rm.Success) return false;
                    var t = rm.Groups[1].Value.Trim();
                    return !computeCommandLists.Contains(t) && !strippedSections.Contains(t);
                });

                if (callsCompute && !callsNonCompute)
                {
                    foreach (var l in currentBlock)
                    {
                        if (!ShouldStripPresentLine(l.Trim(), strippedSections, shapePipes))
                        {
                            deferredOut.Add(l);
                        }
                    }
                }
                else
                {
                    var filtered = new List<string>();
                    foreach (var l in currentBlock)
                    {
                        if (!ShouldStripPresentLine(l.Trim(), strippedSections, shapePipes, uiSavedSlotResources))
                        {
                            filtered.Add(RewritePresentUiRestoreLine(l, uiSavedSlotResources));
                        }
                    }
                    // Drop empty `if ... / endif` shells left behind when a stripped single-call block (e.g. CommandListCreditInfo) was removed.
                    var hasActionableLine = filtered.Any(l => !Regex.IsMatch(l.Trim(), @"^(?:if\b|elif\b|else\b|endif\b)", RegexOptions.IgnoreCase));
                    if (hasActionableLine)
                    {
                        presentOut.AddRange(filtered);
                    }
                }
                currentBlock.Clear();
            }

            foreach (var rawLine in body.Split(['\r', '\n']))
            {
                var trimmed = rawLine.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;

                if (Regex.IsMatch(trimmed, @"^if\b", RegexOptions.IgnoreCase))
                {
                    depth++;
                    currentBlock.Add(trimmed);
                    continue;
                }
                if (Regex.IsMatch(trimmed, @"^(?:elif|else\s+if|else)\b", RegexOptions.IgnoreCase))
                {
                    currentBlock.Add(trimmed);
                    continue;
                }
                if (Regex.IsMatch(trimmed, @"^endif\b", RegexOptions.IgnoreCase))
                {
                    currentBlock.Add(trimmed);
                    if (depth > 0) depth--;
                    if (depth == 0) FlushBlock();
                    continue;
                }

                currentBlock.Add(trimmed);
                if (depth == 0) FlushBlock();
            }
            FlushBlock();
        }

        return (presentOut, deferredOut);
    }

    private static HashSet<string> CollectKeyWrittenVariables(List<(string Name, string Body)> keySections)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, body) in keySections)
        {
            foreach (var rawLine in body.Split(['\r', '\n']))
            {
                var code = rawLine.Split(';')[0].Trim();
                var m = Regex.Match(code, @"^(\$[A-Za-z_][A-Za-z0-9_]*)[ \t]*=", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    result.Add(m.Groups[1].Value);
                }
            }
        }
        return result;
    }

    private static HashSet<string> CollectPersistVariables(List<string> constantsLines)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in constantsLines)
        {
            var m = Regex.Match(line.Split(';')[0].Trim(), @"^global[ \t]+persist[ \t]+(\$[A-Za-z_][A-Za-z0-9_]*)\b", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                result.Add(m.Groups[1].Value);
            }
        }
        return result;
    }

    /// <summary>
    /// Debounces DX11 1-frame draw-presence pulse latches in <c>[Present]</c> (e.g.
    /// <c>$hb = $attack</c> followed by <c>$attack = 0</c>, used by Ye Shunguang transformation mods).
    /// Under DX12 multithreaded command-list recording and first-draw <c>[Present]</c> execution,
    /// frames in flight overlap with <c>Present</c>, causing a 1-frame pulse to randomly read 0
    /// and flicker form state every few frames. Extending the hold by an 8-frame grace counter
    /// eliminates flicker while cleanly clearing ~0.1s after the form ends.
    /// </summary>
    public static List<string> DebouncePresentFrameLatches(
        IReadOnlyList<string> presentLines,
        HashSet<string> keyWrittenVars,
        HashSet<string> persistVars,
        List<string> extraConstantsLines,
        HashSet<string> seenGlobals,
        int graceFrames = 8)
    {
        if (presentLines.Count < 2 || graceFrames <= 0)
        {
            return presentLines.ToList();
        }

        // Compute depth-0 lines and locate top-level `$pulse = 0` resets.
        var depths = new int[presentLines.Count];
        var depth = 0;
        for (var i = 0; i < presentLines.Count; i++)
        {
            var t = presentLines[i].Split(';')[0].Trim();
            if (Regex.IsMatch(t, @"^endif\b", RegexOptions.IgnoreCase))
            {
                if (depth > 0) depth--;
                depths[i] = depth;
                continue;
            }
            depths[i] = depth;
            if (Regex.IsMatch(t, @"^if\b", RegexOptions.IgnoreCase))
            {
                depth++;
            }
        }

        var latchCandidates = new Dictionary<int, (string Lhs, string Rhs)>();
        for (var i = 0; i < presentLines.Count; i++)
        {
            if (depths[i] != 0) continue;
            var code = presentLines[i].Split(';')[0].Trim();
            var copyM = Regex.Match(code, @"^(\$[A-Za-z_][A-Za-z0-9_]*)[ \t]*=[ \t]*(\$[A-Za-z_][A-Za-z0-9_]*)[ \t]*$", RegexOptions.IgnoreCase);
            if (!copyM.Success) continue;
            var lhs = copyM.Groups[1].Value;
            var rhs = copyM.Groups[2].Value;
            if (lhs.Equals(rhs, StringComparison.OrdinalIgnoreCase)) continue;
            if (persistVars.Contains(rhs) || keyWrittenVars.Contains(rhs)) continue;

            // Verify a subsequent depth-0 reset `$rhs = 0` (or `post $rhs = 0`) exists before any non-zero write to `$rhs`.
            var hasZeroReset = false;
            for (var j = i + 1; j < presentLines.Count; j++)
            {
                if (depths[j] != 0) continue;
                var nextCode = presentLines[j].Split(';')[0].Trim();
                var assignM = Regex.Match(nextCode, @"^(?:post[ \t]+)?(\$[A-Za-z_][A-Za-z0-9_]*)[ \t]*=[ \t]*(.+)$", RegexOptions.IgnoreCase);
                if (!assignM.Success || !assignM.Groups[1].Value.Equals(rhs, StringComparison.OrdinalIgnoreCase)) continue;
                var val = assignM.Groups[2].Value.Trim();
                if (Regex.IsMatch(val, @"^0(?:\.0+)?$"))
                {
                    hasZeroReset = true;
                }
                break;
            }

            if (hasZeroReset)
            {
                latchCandidates[i] = (lhs, rhs);
            }
        }

        if (latchCandidates.Count == 0)
        {
            return presentLines.ToList();
        }

        var output = new List<string>(presentLines.Count + latchCandidates.Count * 6);
        for (var i = 0; i < presentLines.Count; i++)
        {
            if (!latchCandidates.TryGetValue(i, out var pair))
            {
                output.Add(presentLines[i]);
                continue;
            }

            var graceVar = $"$__pb_latch_{pair.Lhs.TrimStart('$')}";
            if (seenGlobals.Add(graceVar))
            {
                extraConstantsLines.Add($"global {graceVar} = 0");
            }

            output.Add($"if {pair.Rhs} != 0");
            output.Add($"    {pair.Lhs} = {pair.Rhs}");
            output.Add($"    {graceVar} = {graceFrames}");
            output.Add($"elif {graceVar} > 0");
            output.Add($"    {graceVar} = {graceVar} - 1");
            output.Add("else");
            output.Add($"    {pair.Lhs} = 0");
            output.Add("endif");
        }

        return output;
    }

    private static HashSet<string> CollectComputeCommandLists(
        List<(string IniPath, string Name, string Body)> commandLists,
        Dictionary<string, TextureComputeShaderInfo>? textureComputeShaders)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var texCsNames = textureComputeShaders?.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (_, name, body) in commandLists)
        {
            if (Regex.IsMatch(body, @"^[ \t]*(?:cs-[tu]\d+|dispatch)[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                set.Add(name);
                continue;
            }
            foreach (Match rm in Regex.Matches(body, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                if (texCsNames.Contains(rm.Groups[1].Value.Trim()))
                {
                    set.Add(name);
                    break;
                }
            }
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (_, name, body) in commandLists)
            {
                if (set.Contains(name)) continue;
                var runs = Regex.Matches(body, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                    .Select(m => m.Groups[1].Value.Trim())
                    .ToList();
                if (runs.Count > 0 && runs.All(r => set.Contains(r) || texCsNames.Contains(r)))
                {
                    set.Add(name);
                    changed = true;
                }
            }
        }
        return set;
    }

    private static bool ShouldStripPresentLine(
        string trimmedLine,
        HashSet<string> strippedSections,
        Dictionary<string, ShapeKeyPipeline> shapePipes,
        HashSet<string>? uiSavedSlotResources = null)
    {
        var runM = Regex.Match(trimmedLine, @"^(?:pre[ \t]+|post[ \t]+)?run\s*=\s*([^\s;]+)", RegexOptions.IgnoreCase);
        if (runM.Success && strippedSections.Contains(runM.Groups[1].Value.Trim()))
        {
            return true;
        }

        var copyDescM = Regex.Match(trimmedLine, @"^(Resource[^\s=]+)\s*=\s*copy_desc\b", RegexOptions.IgnoreCase);
        if (copyDescM.Success && shapePipes.ContainsKey(copyDescM.Groups[1].Value.Trim()))
        {
            return true;
        }

        var saveUiM = Regex.Match(trimmedLine, @"^(?:pre[ \t]+|post[ \t]+)?(Resource[^\s=]+)\s*=\s*ref\s+(?:ps|vs)-t(\d+)\b", RegexOptions.IgnoreCase);
        if (saveUiM.Success
            && int.TryParse(saveUiM.Groups[2].Value, out var slotNum)
            && slotNum >= 50
            && (uiSavedSlotResources is null || uiSavedSlotResources.Contains(saveUiM.Groups[1].Value.Trim())))
        {
            return true;
        }

        return false;
    }

    private static string RewritePresentUiRestoreLine(string line, HashSet<string>? uiSavedSlotResources)
    {
        if (uiSavedSlotResources is null || uiSavedSlotResources.Count == 0)
        {
            return line;
        }

        var m = Regex.Match(line.Trim(), @"^(?:(pre|post)[ \t]+)?ps-t(\d+)\s*=\s*(?:ref\s+)?(Resource[^\s;]+)$", RegexOptions.IgnoreCase);
        if (m.Success
            && int.TryParse(m.Groups[2].Value, out var slotNum)
            && slotNum >= 50
            && uiSavedSlotResources.Contains(m.Groups[3].Value.Trim()))
        {
            var phase = m.Groups[1].Success ? m.Groups[1].Value + " " : string.Empty;
            return $"{phase}ps-t{slotNum} = null";
        }

        return line;
    }

    private static bool ReferencesStrippedSection(string body, HashSet<string> strippedSections)
    {
        if (strippedSections.Count == 0) return false;
        foreach (Match m in Regex.Matches(body, @"^[ \t]*run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            if (strippedSections.Contains(m.Groups[1].Value.Trim()))
            {
                return true;
            }
        }
        return false;
    }

    private static string BuildCleanSkipBody(string rawBody, HashSet<string>? strippedSections = null)
    {
        var sb = new StringBuilder();
        foreach (var raw in rawBody.Split(['\r', '\n']))
        {
            var t = raw.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith(';')) continue;
            if (Regex.IsMatch(t, @"^(?:hash|match_priority|match_first_index|match_index_count|filter_index|checktextureoverride)\s*=", RegexOptions.IgnoreCase)) continue;
            if (ExternalLibraryAdapter.ShouldDropExternalStatementLine(t, raw, preserveStandardRabbitFxPbrSlots: false)) continue;

            var runMatch = Regex.Match(t, @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.IgnoreCase);
            if (runMatch.Success && strippedSections is not null && strippedSections.Contains(runMatch.Groups[1].Value.Trim()))
            {
                continue;
            }

            sb.AppendLine(raw.TrimEnd());
        }
        var cleaned = Dx11IniSyntax.SanitizeUnbalancedControlFlow(sb.ToString());
        return string.IsNullOrWhiteSpace(cleaned) ? "handling = skip" : cleaned;
    }

    /// <summary>
    /// Normalizes Resource* and global $var reference casing to match their declared section/constant definitions.
    /// DX11 3DMigoto lookups are case-insensitive, whereas DX12 runtime lookups can be case-sensitive.
    /// </summary>
    public static string NormalizeIdentifierCasing(string iniText)
    {
        var declaredResources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var declaredGlobals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match hm in Regex.Matches(iniText, @"^\[[ \t]*(Resource[^\]\r\n]+)[ \t]*\]", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            var resName = hm.Groups[1].Value.Trim();
            declaredResources.TryAdd(resName, resName);
        }

        foreach (Match gm in Regex.Matches(iniText, @"^[ \t]*global(?:[ \t]+persist)?[ \t]+(\$[A-Za-z0-9_]+)\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            var varName = gm.Groups[1].Value;
            declaredGlobals.TryAdd(varName, varName);
        }

        if (declaredResources.Count == 0 && declaredGlobals.Count == 0)
        {
            return iniText;
        }

        return Regex.Replace(iniText, @"^[^\r\n]+", lineMatch =>
        {
            var line = lineMatch.Value;
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith(';') || trimmed.StartsWith('['))
            {
                return line;
            }

            var semiIdx = line.IndexOf(';');
            var code = semiIdx >= 0 ? line[..semiIdx] : line;
            var comment = semiIdx >= 0 ? line[semiIdx..] : string.Empty;

            if (declaredResources.Count > 0 && code.Contains("Resource", StringComparison.OrdinalIgnoreCase))
            {
                code = Regex.Replace(code, @"\bResource[A-Za-z0-9_.-]+\b", m =>
                    declaredResources.TryGetValue(m.Value, out var canon) ? canon : m.Value,
                    RegexOptions.IgnoreCase);
            }

            if (declaredGlobals.Count > 0 && code.Contains('$'))
            {
                code = Regex.Replace(code, @"\$[A-Za-z0-9_]+\b", m =>
                    declaredGlobals.TryGetValue(m.Value, out var canon) ? canon : m.Value);
            }

            return code + comment;
        }, RegexOptions.Multiline);
    }

    internal static void RelocateCrossPartVsCb1BorrowedDraws(
        List<(IbDrawInfo Draw, CharacterPartProfile Part, PartDrawRange Range, VbGroupInfo? VbGroup)> matchedDraws)
    {
        if (matchedDraws.Count < 2) return;

        // Find producer draw sections that capture `ResourceX = copy vs-cb1` (their own SkinnedMeshRenderer UnityPerDraw CB1).
        var cb1ProducerByAlias = new Dictionary<string, (int DrawIndex, string PartId)>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < matchedDraws.Count; i++)
        {
            var (draw, part, _, _) = matchedDraws[i];
            if (draw.IsNullIb || part.PreSkin is null) continue;
            foreach (Match m in Regex.Matches(draw.Body, @"^[ \t]*(Resource[A-Za-z0-9_.-]+)[ \t]*=[ \t]*copy[ \t]+vs-cb1\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                cb1ProducerByAlias.TryAdd(m.Groups[1].Value.Trim(), (i, part.PartId));
            }
        }

        if (cb1ProducerByAlias.Count == 0) return;

        var appendedByProducer = new Dictionary<int, List<string>>();
        var relocatedIbByProducer = new Dictionary<int, string>();
        var cb1AssignRx = new Regex(@"^[ \t]*vs-cb1[ \t]*=[ \t]*(?:ref[ \t]+)?(Resource[A-Za-z0-9_.-]+)\b", RegexOptions.IgnoreCase);
        var preambleLineRx = new Regex(@"^[ \t]*(?:(?:ib|vb0|vb1|vb2|vb3)[ \t]*=|Resource[A-Za-z0-9_.-]+[ \t]*=[ \t]*(?:ref|copy)[ \t]+vs-cb1\b)", RegexOptions.IgnoreCase);
        var stripRelocatedLineRx = new Regex(@"^[ \t]*(?:(?:ib|vb0|vb1|vb2|vb3|vs-cb1)[ \t]*=|Resource[A-Za-z0-9_.-]+[ \t]*=[ \t]*(?:ref|copy)[ \t]+vs-cb1\b)", RegexOptions.IgnoreCase);
        var stripRelocatedKeepIbRx = new Regex(@"^[ \t]*(?:(?:vb0|vb1|vb2|vb3|vs-cb1)[ \t]*=|Resource[A-Za-z0-9_.-]+[ \t]*=[ \t]*(?:ref|copy)[ \t]+vs-cb1\b)", RegexOptions.IgnoreCase);
        var ibAssignRx = new Regex(@"^[ \t]*ib[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);

        for (var cIdx = 0; cIdx < matchedDraws.Count; cIdx++)
        {
            var (cDraw, cPart, cRange, cVg) = matchedDraws[cIdx];
            if (cDraw.IsNullIb || cPart.PreSkin is null) continue;

            var lines = cDraw.Body.Replace("\r\n", "\n").Split('\n');
            var removed = new bool[lines.Length];
            var anyRelocated = false;

            // Track if/endif nesting depth per line.
            var depthAt = new int[lines.Length];
            var depth = 0;
            for (var li = 0; li < lines.Length; li++)
            {
                var tr = lines[li].TrimStart();
                if (Regex.IsMatch(tr, @"^endif\b", RegexOptions.IgnoreCase))
                {
                    depth = Math.Max(0, depth - 1);
                    depthAt[li] = depth;
                }
                else
                {
                    depthAt[li] = depth;
                    if (Regex.IsMatch(tr, @"^if\b", RegexOptions.IgnoreCase))
                    {
                        depth++;
                    }
                }
            }

            for (var li = 0; li < lines.Length; li++)
            {
                if (removed[li] || depthAt[li] != 0) continue;
                var m = cb1AssignRx.Match(lines[li]);
                if (!m.Success) continue;

                var alias = m.Groups[1].Value.Trim();
                if (!cb1ProducerByAlias.TryGetValue(alias, out var prod)
                    || prod.DrawIndex == cIdx
                    || prod.PartId.Equals(cPart.PartId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Walk backward across the contiguous borrowed preamble (`ib =`, `vb0..3 =`, `ResourceBodyCB1 = ref vs-cb1`).
                var blockStart = li;
                var back = li - 1;
                while (back >= 0 && !removed[back] && depthAt[back] == 0)
                {
                    var tr = lines[back].Trim();
                    if (preambleLineRx.IsMatch(lines[back]) || string.IsNullOrEmpty(tr) || tr.StartsWith(';'))
                    {
                        if (preambleLineRx.IsMatch(lines[back]))
                        {
                            blockStart = back;
                        }
                        back--;
                    }
                    else
                    {
                        break;
                    }
                }

                // Walk forward until `vs-cb1` is restored at depth 0, a new `ib =` starts at depth 0, or end of section.
                var blockEnd = li;
                var hasDrawCall = false;
                for (var fwd = li + 1; fwd < lines.Length; fwd++)
                {
                    if (depthAt[fwd] == 0)
                    {
                        var restoreMatch = cb1AssignRx.Match(lines[fwd]);
                        if (restoreMatch.Success)
                        {
                            blockEnd = fwd; // include restore line in removal from consumer
                            break;
                        }
                        if (ibAssignRx.IsMatch(lines[fwd]))
                        {
                            break;
                        }
                    }
                    if (Regex.IsMatch(lines[fwd], @"^[ \t]*draw(?:indexed)?\b", RegexOptions.IgnoreCase))
                    {
                        hasDrawCall = true;
                    }
                    blockEnd = fwd;
                }

                if (!hasDrawCall) continue;

                var (pDrawOrig, _, _, _) = matchedDraws[prod.DrawIndex];
                var producerLacksIb = string.IsNullOrEmpty(pDrawOrig.IndexResource) && !ibAssignRx.IsMatch(pDrawOrig.Body);
                var stripRx = producerLacksIb ? stripRelocatedKeepIbRx : stripRelocatedLineRx;

                var relocatedLines = new List<string>();
                var relocatedRawSlice = string.Join("\n", lines[blockStart..(blockEnd + 1)]);
                var relocatedHasOwnTex = Dx11IniSyntax.ContainsTextureBinding(relocatedRawSlice);
                var producerHasRealTex = Regex.IsMatch(
                    pDrawOrig.Body,
                    @"^[ \t]*(?:Resource\\(?:ZZMI|PB|RabbitFX)\\[A-Za-z0-9_]+|ps-t\d+)[ \t]*=[ \t]*(?:ref[ \t]+)?(?!null\b)[^\s;]+",
                    RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (producerLacksIb && !producerHasRealTex && Dx11IniSyntax.ContainsTextureBinding(cDraw.Body))
                {
                    // Copy consumer's texture-setup preamble (up to its first depth-0 `ib =` or `drawindexed`) so a
                    // capture-only producer (e.g. ArmsRibbonA with commented-out own IB/textures) renders with the right maps.
                    for (var pi = 0; pi < blockStart; pi++)
                    {
                        var pt = lines[pi].Trim();
                        if (depthAt[pi] == 0 && (ibAssignRx.IsMatch(lines[pi]) || Regex.IsMatch(pt, @"^draw(?:indexed)?\b", RegexOptions.IgnoreCase)))
                        {
                            break;
                        }
                        if (Regex.IsMatch(pt, @"^(?:hash|match_first_index|match_index_count|match_priority|handling)\s*=", RegexOptions.IgnoreCase)) continue;
                        if (preambleLineRx.IsMatch(lines[pi])) continue;
                        if (!string.IsNullOrEmpty(pt) && !pt.StartsWith(';'))
                        {
                            relocatedLines.Add(lines[pi]);
                        }
                    }
                }
                else if (!relocatedHasOwnTex)
                {
                    // Relocated draws originally executed inside the consumer section with the consumer's textures bound.
                    // Rebind the consumer's textures (both classic sibling `this =` overrides and inline texture preamble)
                    // before the relocated draws so they do not inherit the producer's unrelated textures (e.g. Hair maps on LowerBody).
                    var emittedConsumerSlots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (cDraw.SiblingTextures is { Count: > 0 })
                    {
                        foreach (var (slotKind, rawTexBody, _) in cDraw.SiblingTextures)
                        {
                            var slotName = Dx11IniSyntax.ResolveTextureSlot(slotKind, cPart.TextureSlotMap);
                            if (string.IsNullOrEmpty(slotName) || !emittedConsumerSlots.Add(slotName)) continue;
                            foreach (var rawTexLine in rawTexBody.Split(['\r', '\n']))
                            {
                                var trTex = rawTexLine.Trim();
                                if (string.IsNullOrEmpty(trTex) || trTex.StartsWith(';')) continue;
                                if (Regex.IsMatch(trTex, @"^(?:hash|match_priority|filter_index|handling)\s*=", RegexOptions.IgnoreCase)) continue;
                                var thisMatch = Regex.Match(rawTexLine, @"^([ \t]*)this[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
                                if (thisMatch.Success)
                                {
                                    relocatedLines.Add($"{thisMatch.Groups[1].Value}{slotName} = {thisMatch.Groups[2].Value.Trim()}");
                                }
                                else
                                {
                                    relocatedLines.Add(rawTexLine.TrimEnd());
                                }
                            }
                        }
                    }

                    // Also carry forward inline texture bindings (e.g. `ps-t4 = ...`, `Resource\ZZMI\* = ...`) declared in the
                    // consumer before its first depth-0 draw call, skipping any ps-tN slot already covered by SiblingTextures.
                    for (var pi = 0; pi < blockStart; pi++)
                    {
                        var pt = lines[pi].Trim();
                        if (depthAt[pi] == 0 && Regex.IsMatch(pt, @"^draw(?:indexed)?\b", RegexOptions.IgnoreCase))
                        {
                            break;
                        }
                        if (depthAt[pi] != 0) continue;
                        var psSlotMatch = Regex.Match(pt, @"^(ps-t\d+)\s*=\s*(?:ref\s+)?(?!null\b)[^\s;]+", RegexOptions.IgnoreCase);
                        if (psSlotMatch.Success)
                        {
                            if (emittedConsumerSlots.Add(psSlotMatch.Groups[1].Value))
                            {
                                relocatedLines.Add(lines[pi]);
                            }
                            continue;
                        }
                        if (Regex.IsMatch(pt, @"^Resource\\(?:ZZMI|PB|RabbitFX)\\[A-Za-z0-9_]+\s*=\s*(?:ref\s+)?(?!null\b)[^\s;]+", RegexOptions.IgnoreCase))
                        {
                            relocatedLines.Add(lines[pi]);
                        }
                    }
                }
                for (var k = blockStart; k <= blockEnd; k++)
                {
                    removed[k] = true;
                    if (!stripRx.IsMatch(lines[k]))
                    {
                        if (producerLacksIb)
                        {
                            var ibm = ibAssignRx.Match(lines[k]);
                            if (ibm.Success && !relocatedIbByProducer.ContainsKey(prod.DrawIndex))
                            {
                                var ibName = ibm.Groups[1].Value.Trim();
                                if (!ibName.Equals("null", StringComparison.OrdinalIgnoreCase))
                                {
                                    relocatedIbByProducer[prod.DrawIndex] = ibName;
                                }
                            }
                        }
                        relocatedLines.Add(lines[k]);
                    }
                }

                if (!appendedByProducer.TryGetValue(prod.DrawIndex, out var prodList))
                {
                    prodList = [];
                    appendedByProducer[prod.DrawIndex] = prodList;
                }
                prodList.AddRange(relocatedLines);
                anyRelocated = true;
                li = blockEnd;
            }

            if (anyRelocated)
            {
                var remaining = new List<string>(lines.Length);
                for (var li = 0; li < lines.Length; li++)
                {
                    if (!removed[li]) remaining.Add(lines[li]);
                }
                matchedDraws[cIdx] = (cDraw with { Body = string.Join("\n", remaining) }, cPart, cRange, cVg);
            }
        }

        foreach (var (pIdx, extraLines) in appendedByProducer)
        {
            var (pDraw, pPart, pRange, pVg) = matchedDraws[pIdx];
            var combined = pDraw.Body.TrimEnd() + "\n" + string.Join("\n", extraLines);
            var updatedDraw = relocatedIbByProducer.TryGetValue(pIdx, out var newIb) && string.IsNullOrEmpty(pDraw.IndexResource)
                ? pDraw with { IndexResource = newIb, Body = combined }
                : pDraw with { Body = combined };
            matchedDraws[pIdx] = (updatedDraw, pPart, pRange, pVg);
        }
    }

    internal static string EnforceCharacterActiveKeyGating(string iniText)
    {
        var newline = iniText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var rawLines = iniText.Replace("\r\n", "\n").Split('\n');

        // Split INI into (headerName, lines) blocks preserving preamble (headerName == null).
        var sections = new List<(string? Name, List<string> Lines)>();
        string? curName = null;
        var curLines = new List<string>();
        foreach (var line in rawLines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length > 2)
            {
                sections.Add((curName, curLines));
                curName = trimmed[1..^1].Trim();
                curLines = [line];
            }
            else
            {
                curLines.Add(line);
            }
        }
        sections.Add((curName, curLines));

        bool IsKeySection(string? name) => name is not null && name.StartsWith("Key", StringComparison.OrdinalIgnoreCase);
        bool IsPreSkinCmd(string? name) => name is not null && name.StartsWith("CommandList_PreSkin_", StringComparison.OrdinalIgnoreCase);
        bool IsCharDrawOrTex(string? name) =>
            name is not null
            && name.StartsWith("TextureOverride_", StringComparison.OrdinalIgnoreCase)
            && !name.StartsWith("TextureOverride_PreSkin_", StringComparison.OrdinalIgnoreCase);

        if (!sections.Any(s => IsKeySection(s.Name))
            || !sections.Any(s => IsPreSkinCmd(s.Name) || IsCharDrawOrTex(s.Name)))
        {
            return iniText;
        }

        // 1. Discover any active-like global variables that are set non-zero in PreSkin/Draw AND reset in [Present].
        var activeAssignRx = new Regex(@"^[ \t]*(\$[A-Za-z0-9_]*active[A-Za-z0-9_]*)[ \t]*=[ \t]*([1-9]\d*)(?:[ \t]*(?:;.*)?)$", RegexOptions.IgnoreCase);
        var presentResetRx = new Regex(@"^[ \t]*post[ \t]+(\$[A-Za-z0-9_]*active[A-Za-z0-9_]*)[ \t]*=", RegexOptions.IgnoreCase);

        var assignedNonZeroVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assignedOrder = new List<string>();
        var presentResetVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (sName, sLines) in sections)
        {
            if (IsPreSkinCmd(sName) || IsCharDrawOrTex(sName))
            {
                foreach (var l in sLines)
                {
                    var m = activeAssignRx.Match(l);
                    if (m.Success)
                    {
                        var v = m.Groups[1].Value;
                        if (assignedNonZeroVars.Add(v)) assignedOrder.Add(v);
                    }
                }
            }
            else if (sName is not null && sName.Equals("Present", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var l in sLines)
                {
                    var m = presentResetRx.Match(l);
                    if (m.Success) presentResetVars.Add(m.Groups[1].Value);
                }
            }
        }

        var liveActiveVars = new HashSet<string>(
            assignedOrder.Where(v => presentResetVars.Contains(v)),
            StringComparer.OrdinalIgnoreCase);
        var primaryActiveVar = assignedOrder.FirstOrDefault(v => liveActiveVars.Contains(v));

        // 2. Check which [Key*] sections need character-presence gating.
        var condLineRx = new Regex(@"^([ \t]*condition[ \t]*=[ \t]*)(.+?)([ \t]*(?:;.*)?)$", RegexOptions.IgnoreCase);
        var activeVarTokenRx = new Regex(@"\$[A-Za-z0-9_]*active[A-Za-z0-9_]*", RegexOptions.IgnoreCase);
        var deadActiveCmpRx = new Regex(
            @"(\$[A-Za-z0-9_]*active[A-Za-z0-9_]*)[ \t]*(?:(?:==|<=)[ \t]*0|(?:==|>=)[ \t]*[1-9]\d*|(?:>|!=)[ \t]*0)\b",
            RegexOptions.IgnoreCase);
        var deadActiveBareRx = new Regex(
            @"(?<![A-Za-z0-9_])(\$[A-Za-z0-9_]*active[A-Za-z0-9_]*)(?![A-Za-z0-9_]|[ \t]*(?:==|!=|<=|>=|<|>))",
            RegexOptions.IgnoreCase);

        bool IsConditionAlreadyGated(string expr)
        {
            foreach (Match tm in activeVarTokenRx.Matches(expr))
            {
                var tok = tm.Value;
                if (!assignedNonZeroVars.Contains(tok)) continue;
                // Ensure it is not negated (`$active == 0` / `$active <= 0`).
                var after = expr[(tm.Index + tm.Length)..];
                if (Regex.IsMatch(after, @"^[ \t]*(?:==|<=)[ \t]*0\b")) continue;
                return true;
            }
            return false;
        }

        var needsGatingIndices = new List<int>();
        for (var i = 0; i < sections.Count; i++)
        {
            if (!IsKeySection(sections[i].Name)) continue;
            var condLine = sections[i].Lines.Skip(1).FirstOrDefault(l => condLineRx.IsMatch(l));
            if (condLine is null)
            {
                needsGatingIndices.Add(i);
            }
            else
            {
                var expr = condLineRx.Match(condLine).Groups[2].Value.Trim();
                if (!IsConditionAlreadyGated(expr))
                {
                    needsGatingIndices.Add(i);
                }
            }
        }

        if (needsGatingIndices.Count == 0)
        {
            return iniText;
        }

        var gateVar = primaryActiveVar ?? "$pb_active";
        var gateExpr = $"{gateVar} > 0";

        // 3. Apply gating to each ungated [Key*] section.
        foreach (var idx in needsGatingIndices)
        {
            var sLines = sections[idx].Lines;
            var condIdx = -1;
            for (var li = 1; li < sLines.Count; li++)
            {
                if (condLineRx.IsMatch(sLines[li]))
                {
                    condIdx = li;
                    break;
                }
            }

            if (condIdx < 0)
            {
                sLines.Insert(1, $"condition = {gateExpr}");
            }
            else
            {
                var cm = condLineRx.Match(sLines[condIdx]);
                var prefix = cm.Groups[1].Value;
                var expr = cm.Groups[2].Value.Trim();
                var suffix = cm.Groups[3].Value;

                // Replace dead `$active == 0` / `$active == 1` / `$active > 0` / bare `$active`
                // (when that var is never assigned non-zero anywhere in the DX12 INI, e.g. original
                // `$active = 1` lived exclusively in a stripped DX11 `*Blend` section) directly with `$gateVar > 0`.
                var replacedDead = false;
                var rewritten = deadActiveCmpRx.Replace(expr, dm =>
                {
                    var v = dm.Groups[1].Value;
                    if (!assignedNonZeroVars.Contains(v))
                    {
                        replacedDead = true;
                        return gateExpr;
                    }
                    return dm.Value;
                });
                rewritten = deadActiveBareRx.Replace(rewritten, dm =>
                {
                    var v = dm.Groups[1].Value;
                    if (!assignedNonZeroVars.Contains(v) && !v.Equals(gateVar, StringComparison.OrdinalIgnoreCase))
                    {
                        replacedDead = true;
                        return gateExpr;
                    }
                    return dm.Value;
                });

                if (replacedDead)
                {
                    if (rewritten.Contains("||", StringComparison.Ordinal))
                    {
                        var terms = rewritten.Split("||").Select(t =>
                        {
                            var tt = t.Trim();
                            return tt.Contains(gateExpr, StringComparison.OrdinalIgnoreCase) || IsConditionAlreadyGated(tt)
                                ? tt
                                : $"{gateExpr} && {tt}";
                        });
                        sLines[condIdx] = $"{prefix}{string.Join(" || ", terms)}{suffix}";
                    }
                    else
                    {
                        sLines[condIdx] = $"{prefix}{rewritten}{suffix}";
                    }
                }
                else if (rewritten.Contains("||", StringComparison.Ordinal))
                {
                    var terms = rewritten.Split("||").Select(t => $"{gateExpr} && {t.Trim()}");
                    sLines[condIdx] = $"{prefix}{string.Join(" || ", terms)}{suffix}";
                }
                else
                {
                    sLines[condIdx] = $"{prefix}{gateExpr} && {rewritten}{suffix}";
                }
            }
        }

        // 4. If we synthesized `$pb_active`, wire it into [Constants], [Present], and character PreSkin/Draw sections.
        if (primaryActiveVar is null)
        {
            var constIdx = sections.FindIndex(s => s.Name is not null && s.Name.Equals("Constants", StringComparison.OrdinalIgnoreCase));
            if (constIdx >= 0)
            {
                if (!sections[constIdx].Lines.Any(l => Regex.IsMatch(l, @"^[ \t]*global\b[^;]*\$pb_active\b", RegexOptions.IgnoreCase)))
                {
                    sections[constIdx].Lines.Insert(1, "global $pb_active = 0");
                }
            }
            else
            {
                sections.Insert(1, ("Constants", ["[Constants]", "global $pb_active = 0", ""]));
                constIdx = 1;
            }

            var presentIdx = sections.FindIndex(s => s.Name is not null && s.Name.Equals("Present", StringComparison.OrdinalIgnoreCase));
            if (presentIdx >= 0)
            {
                if (!sections[presentIdx].Lines.Any(l => Regex.IsMatch(l, @"^[ \t]*post[ \t]+\$pb_active\b", RegexOptions.IgnoreCase)))
                {
                    sections[presentIdx].Lines.Insert(1, "post $pb_active = 0");
                }
            }
            else
            {
                sections.Insert(constIdx + 1, ("Present", ["[Present]", "post $pb_active = 0", ""]));
            }

            var metaLineRx = new Regex(@"^[ \t]*(?:hash|match_[a-z0-9_]+|handling|filter_index)[ \t]*=", RegexOptions.IgnoreCase);
            foreach (var (sName, sLines) in sections)
            {
                if (IsPreSkinCmd(sName))
                {
                    if (!sLines.Any(l => Regex.IsMatch(l, @"^[ \t]*\$pb_active[ \t]*=", RegexOptions.IgnoreCase)))
                    {
                        sLines.Insert(1, "$pb_active = 1");
                    }
                }
                else if (IsCharDrawOrTex(sName))
                {
                    if (!sLines.Any(l => Regex.IsMatch(l, @"^[ \t]*\$pb_active[ \t]*=", RegexOptions.IgnoreCase)))
                    {
                        var insertAt = 1;
                        while (insertAt < sLines.Count && (string.IsNullOrWhiteSpace(sLines[insertAt]) || metaLineRx.IsMatch(sLines[insertAt])))
                        {
                            insertAt++;
                        }
                        sLines.Insert(insertAt, "$pb_active = 1");
                    }
                }
            }
        }

        return string.Join(newline, sections.SelectMany(s => s.Lines));
    }

    internal static bool HasTransitivePsSlotBinding(
        string body,
        string targetSlot,
        Dictionary<string, string> callableBodies,
        Dictionary<string, string>? slotMap,
        HashSet<string>? visited = null)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        if (Dx11IniSyntax.CollectBoundPsSlots(body, slotMap).Contains(targetSlot)) return true;

        visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(body, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            var callee = m.Groups[1].Value.Trim();
            if (!visited.Add(callee)) continue;
            if (callableBodies.TryGetValue(callee, out var calleeBody)
                && HasTransitivePsSlotBinding(calleeBody, targetSlot, callableBodies, slotMap, visited))
            {
                return true;
            }
        }
        return false;
    }

    private static string MapZzmiBuiltinResource(string resName, bool useSharedCore)
    {
        if (resName.Equals(@"Resource\ZZMI\FlatNormalMap", StringComparison.OrdinalIgnoreCase))
            return useSharedCore ? Dx12ModService.SharedFlatNormalResourceName : "Resource_PB_FlatNormalMap";
        if (resName.Equals(@"Resource\ZZMI\EmptyGlowMap", StringComparison.OrdinalIgnoreCase))
            return useSharedCore ? Dx12ModService.SharedEmptyGlowResourceName : "Resource_PB_EmptyGlowMap";
        return resName;
    }

    private static bool TryMapSemanticToPbSlotResource(string semanticKind, out string pbResource)
    {
        if (semanticKind.Equals("Diffuse", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("ps-t3", StringComparison.OrdinalIgnoreCase))
        {
            pbResource = Dx12ModService.SharedDiffuseResourceName;
            return true;
        }
        if (semanticKind.Equals("NormalMap", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("Normal", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("ps-t4", StringComparison.OrdinalIgnoreCase))
        {
            pbResource = Dx12ModService.SharedNormalMapResourceName;
            return true;
        }
        if (semanticKind.Equals("LightMap", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("Light", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("ps-t5", StringComparison.OrdinalIgnoreCase))
        {
            pbResource = Dx12ModService.SharedLightMapResourceName;
            return true;
        }
        if (semanticKind.Equals("MaterialMap", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("Material", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("ps-t6", StringComparison.OrdinalIgnoreCase))
        {
            pbResource = Dx12ModService.SharedMaterialMapResourceName;
            return true;
        }
        if (semanticKind.Equals("GlowMap", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("Glow", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("GlowGradient", StringComparison.OrdinalIgnoreCase)
            || semanticKind.StartsWith("WengineFx", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("ps-t7", StringComparison.OrdinalIgnoreCase))
        {
            pbResource = Dx12ModService.SharedGlowMapResourceName;
            return true;
        }
        pbResource = string.Empty;
        return false;
    }

    private static bool TryMapPsSlotNumToPbResource(int slotNum, out string pbResource)
    {
        switch (slotNum)
        {
            case 3: pbResource = Dx12ModService.SharedDiffuseResourceName; return true;
            case 4: pbResource = Dx12ModService.SharedNormalMapResourceName; return true;
            case 5: pbResource = Dx12ModService.SharedLightMapResourceName; return true;
            case 6: pbResource = Dx12ModService.SharedMaterialMapResourceName; return true;
            case 7: pbResource = Dx12ModService.SharedGlowMapResourceName; return true;
            default: pbResource = string.Empty; return false;
        }
    }

    private static bool IsPbBuiltinTextureResource(string resName) =>
        resName.Equals("Resource_PB_FlatNormalMap", StringComparison.OrdinalIgnoreCase)
        || resName.Equals("Resource_PB_EmptyGlowMap", StringComparison.OrdinalIgnoreCase)
        || resName.Equals(Dx12ModService.SharedFlatNormalResourceName, StringComparison.OrdinalIgnoreCase)
        || resName.Equals(Dx12ModService.SharedEmptyGlowResourceName, StringComparison.OrdinalIgnoreCase)
        || resName.Equals(Dx12ModService.SharedDiffuseResourceName, StringComparison.OrdinalIgnoreCase)
        || resName.Equals(Dx12ModService.SharedNormalMapResourceName, StringComparison.OrdinalIgnoreCase)
        || resName.Equals(Dx12ModService.SharedLightMapResourceName, StringComparison.OrdinalIgnoreCase)
        || resName.Equals(Dx12ModService.SharedMaterialMapResourceName, StringComparison.OrdinalIgnoreCase)
        || resName.Equals(Dx12ModService.SharedGlowMapResourceName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Builds a valid 136-byte 4x4 DXT1 neutral flat normal map DDS (RGB565 0x840F ? (131, 129, 123)),
    /// matching ZZZ's flat normal baseline so vanilla normal bumps do not bleed onto modded meshes.
    /// </summary>
    internal static byte[] BuildFlatNormalMapDdsBytes() => BuildSolidDxt1DdsBytes(0x840F);

    /// <summary>
    /// Builds a valid 136-byte 4x4 DXT1 pure-black glow map DDS (RGB565 0x0000 = (0, 0, 0)),
    /// matching ZZMI's EmptyGlowMap fallback so disabled emissive slots stay completely dark.
    /// </summary>
    internal static byte[] BuildEmptyGlowMapDdsBytes() => BuildSolidDxt1DdsBytes(0x0000);

    private static byte[] BuildSolidDxt1DdsBytes(ushort rgb565)
    {
        var buf = new byte[136];
        buf[0] = (byte)'D'; buf[1] = (byte)'D'; buf[2] = (byte)'S'; buf[3] = (byte)' ';
        BitConverter.TryWriteBytes(buf.AsSpan(4, 4), 124u);           // dwSize
        BitConverter.TryWriteBytes(buf.AsSpan(8, 4), 0x81007u);       // CAPS|HEIGHT|WIDTH|PIXELFORMAT|LINEARSIZE
        BitConverter.TryWriteBytes(buf.AsSpan(12, 4), 4u);            // dwHeight
        BitConverter.TryWriteBytes(buf.AsSpan(16, 4), 4u);            // dwWidth
        BitConverter.TryWriteBytes(buf.AsSpan(20, 4), 8u);            // dwPitchOrLinearSize
        BitConverter.TryWriteBytes(buf.AsSpan(28, 4), 1u);            // dwMipMapCount
        BitConverter.TryWriteBytes(buf.AsSpan(76, 4), 32u);           // ddspf.dwSize
        BitConverter.TryWriteBytes(buf.AsSpan(80, 4), 0x4u);          // DDPF_FOURCC
        buf[84] = (byte)'D'; buf[85] = (byte)'X'; buf[86] = (byte)'T'; buf[87] = (byte)'1';
        BitConverter.TryWriteBytes(buf.AsSpan(108, 4), 0x1000u);      // DDSCAPS_TEXTURE
        BitConverter.TryWriteBytes(buf.AsSpan(128, 2), rgb565);       // color0
        BitConverter.TryWriteBytes(buf.AsSpan(130, 2), rgb565);       // color1
        return buf;
    }

    /// <summary>
    /// Removes innermost conditional sub-blocks (<c>if ... endif</c> without <c>else</c>/<c>elif</c>) that bind
    /// <c>vb0 = &lt;So0Alias&gt;</c> when <see cref="Dx11AssetUpgrader.TryBuildCrossPartSo0MergedDraw"/> declined to merge
    /// that cross-part Stream Output vertex buffer (e.g. incompatible producer/consumer Texcoord strides).
    /// Prevents unmerged cross-part index buffers from polluting <c>distinctIbResources</c> or drawing against the consumer's unmerged <c>vb0</c>.
    /// </summary>
    internal static string StripUnmergedSo0BorrowBlocks(
        string body,
        IReadOnlyDictionary<string, (string PreSkinKey, string PartId)> so0ProducerKeyByAlias,
        ISet<string>? strippedConditions = null)
    {
        if (string.IsNullOrWhiteSpace(body) || so0ProducerKeyByAlias.Count == 0)
        {
            return body;
        }

        var lines = body.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();
        var changed = true;
        while (changed)
        {
            changed = false;
            var ifStack = new Stack<(int StartIdx, bool HasElseBranch, bool BindsSo0Alias)>();
            for (var i = 0; i < lines.Count; i++)
            {
                var trimmed = lines[i].Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;

                if (Regex.IsMatch(trimmed, @"^if\b", RegexOptions.IgnoreCase))
                {
                    ifStack.Push((i, false, false));
                    continue;
                }
                if (Regex.IsMatch(trimmed, @"^(?:elif|else\s+if|else)\b", RegexOptions.IgnoreCase))
                {
                    if (ifStack.Count > 0)
                    {
                        var top = ifStack.Pop();
                        ifStack.Push((top.StartIdx, true, top.BindsSo0Alias));
                    }
                    continue;
                }
                if (Regex.IsMatch(trimmed, @"^endif\b", RegexOptions.IgnoreCase))
                {
                    if (ifStack.Count == 0) continue;
                    var frame = ifStack.Pop();
                    if (!frame.HasElseBranch && frame.BindsSo0Alias)
                    {
                        var condMatch = Regex.Match(lines[frame.StartIdx].Trim(), @"^if[ \t]+(.+)$", RegexOptions.IgnoreCase);
                        if (condMatch.Success && strippedConditions is not null)
                        {
                            strippedConditions.Add(NormalizeConditionKey(condMatch.Groups[1].Value));
                        }
                        lines.RemoveRange(frame.StartIdx, i - frame.StartIdx + 1);
                        changed = true;
                        break;
                    }
                    continue;
                }

                if (ifStack.Count > 0)
                {
                    var vb0M = Regex.Match(trimmed, @"^vb0[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
                    if (vb0M.Success && so0ProducerKeyByAlias.ContainsKey(vb0M.Groups[1].Value.Trim()))
                    {
                        var top = ifStack.Pop();
                        ifStack.Push((top.StartIdx, top.HasElseBranch, true));
                    }
                }
            }
        }

        return string.Join("\n", lines);
    }

    private static string NormalizeConditionKey(string expr)
    {
        var semi = expr.IndexOf(';');
        var code = semi >= 0 ? expr[..semi] : expr;
        return Regex.Replace(code.Trim(), @"\s+", " ");
    }

    /// <summary>
    /// Unwraps mirrored producer skip-guards of the form:
    /// <c>if &lt;cond&gt; [empty] else &lt;fallback draws&gt; endif</c>
    /// whenever the matching consumer <c>so0</c> borrow block with <c>&lt;cond&gt;</c> was stripped by
    /// <see cref="StripUnmergedSo0BorrowBlocks"/> (e.g. Rina Nornium lower-body mesh in Hair whose cross-part
    /// <c>$hairso == 1 &amp;&amp; @ps-t3 &amp;&amp; (DRAW_TYPE == 2 || DRAW_TYPE == 4)</c> borrow in Body was stripped).
    /// </summary>
    internal static string UnwrapMirroredSo0SkipGuards(string text, IReadOnlySet<string> strippedConditions)
    {
        if (string.IsNullOrWhiteSpace(text) || strippedConditions.Count == 0)
        {
            return text;
        }

        var lineEnding = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = text.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();
        var changed = true;
        while (changed)
        {
            changed = false;
            var ifStack = new Stack<(int StartIdx, string CondKey, int ElseIdx, bool HasElif, bool ThenHasCode)>();
            for (var i = 0; i < lines.Count; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.StartsWith('['))
                {
                    ifStack.Clear();
                    continue;
                }
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;

                var ifM = Regex.Match(trimmed, @"^if[ \t]+(.+)$", RegexOptions.IgnoreCase);
                if (ifM.Success)
                {
                    ifStack.Push((i, NormalizeConditionKey(ifM.Groups[1].Value), -1, false, false));
                    continue;
                }
                if (Regex.IsMatch(trimmed, @"^(?:elif|else[ \t]+if)\b", RegexOptions.IgnoreCase))
                {
                    if (ifStack.Count > 0)
                    {
                        var top = ifStack.Pop();
                        ifStack.Push((top.StartIdx, top.CondKey, top.ElseIdx, true, top.ThenHasCode));
                    }
                    continue;
                }
                if (Regex.IsMatch(trimmed, @"^else\b", RegexOptions.IgnoreCase))
                {
                    if (ifStack.Count > 0)
                    {
                        var top = ifStack.Pop();
                        ifStack.Push((top.StartIdx, top.CondKey, top.ElseIdx < 0 ? i : top.ElseIdx, top.HasElif, top.ThenHasCode));
                    }
                    continue;
                }
                if (Regex.IsMatch(trimmed, @"^endif\b", RegexOptions.IgnoreCase))
                {
                    if (ifStack.Count == 0) continue;
                    var frame = ifStack.Pop();
                    if (!frame.HasElif
                        && frame.ElseIdx > frame.StartIdx
                        && !frame.ThenHasCode
                        && strippedConditions.Contains(frame.CondKey))
                    {
                        var elseLines = lines.GetRange(frame.ElseIdx + 1, i - frame.ElseIdx - 1);
                        lines.RemoveRange(frame.StartIdx, i - frame.StartIdx + 1);
                        lines.InsertRange(frame.StartIdx, elseLines);
                        changed = true;
                        break;
                    }
                    continue;
                }

                if (ifStack.Count > 0)
                {
                    var top = ifStack.Peek();
                    if (top.ElseIdx < 0 && !top.ThenHasCode)
                    {
                        ifStack.Pop();
                        ifStack.Push((top.StartIdx, top.CondKey, top.ElseIdx, top.HasElif, true));
                    }
                }
            }
        }

        return string.Join(lineEnding, lines);
    }

    /// <summary>
    /// Rewrites surviving DX11-only draw condition predicates (<c>@ps-tN</c>, <c>DRAW_TYPE</c>) inside 3D draw sections
    /// into valid DX12 runtime expressions so conditions never fail to parse or silently skip geometry draws.
    /// </summary>
    internal static string RewriteDx11DrawConditionPredicates(string text)
    {
        if (string.IsNullOrWhiteSpace(text)
            || (!text.Contains("@ps-t", StringComparison.OrdinalIgnoreCase)
                && !text.Contains("DRAW_TYPE", StringComparison.OrdinalIgnoreCase)))
        {
            return text;
        }

        var lineEnding = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = text.Split(["\r\n", "\n"], StringSplitOptions.None);
        var modified = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!Regex.IsMatch(line, @"^[ \t]*(?:if|elif|else[ \t]+if)\b", RegexOptions.IgnoreCase))
            {
                continue;
            }
            if (!line.Contains("@ps-t", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("DRAW_TYPE", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var updated = Regex.Replace(line, @"@ps-t(\d+)\b", "ps-t$1->width > 0", RegexOptions.IgnoreCase);
            updated = Regex.Replace(updated, @"\([ \t]*DRAW_TYPE[ \t]*==[ \t]*(?:2|4)[ \t]*\|\|[ \t]*DRAW_TYPE[ \t]*==[ \t]*(?:2|4)[ \t]*\)", "1", RegexOptions.IgnoreCase);
            updated = Regex.Replace(updated, @"\bDRAW_TYPE[ \t]*==[ \t]*(?:2|4)\b", "1", RegexOptions.IgnoreCase);
            updated = Regex.Replace(updated, @"\bDRAW_TYPE[ \t]*!=[ \t]*1\b", "1", RegexOptions.IgnoreCase);
            updated = Regex.Replace(updated, @"\bDRAW_TYPE[ \t]*==[ \t]*1\b", "0", RegexOptions.IgnoreCase);
            updated = Regex.Replace(updated, @"[ \t]*&&[ \t]*1(?=[ \t]*(?:$|&&|\|\||;))", string.Empty);
            if (!string.Equals(updated, line, StringComparison.Ordinal))
            {
                lines[i] = updated;
                modified = true;
            }
        }

        return modified ? string.Join(lineEnding, lines) : text;
    }

    private static readonly Regex DrawIndexedAutoLineRegex = new(
        @"^[ \t]*drawindexed[ \t]*=[ \t]*auto\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex IbResourceAssignLineRegex = new(
        @"^[ \t]*ib[ \t]*=[ \t]*(?:ref[ \t]+)?(Resource[^\s;]+)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HelperRunLineRegex = new(
        @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*((?:CommandList|CustomShader)[^\s;]+)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool PartPreservesVanillaUncoveredSubparts(
        string drawHash,
        Func<CharacterPartProfile, string> getDrawMatchHash,
        Dx11MatchedModIr analysis,
        Dictionary<string, string> callableBodies,
        Dictionary<string, (string IniPath, string BaseDir, string OrigName, Dictionary<string, string> Kv)> allResources,
        ModSourceVfs vfs)
    {
        var partDraws = analysis.MatchedDraws
            .Where(m => !m.Draw.IsNullIb
                        && !m.Draw.IsSkipOnlyPreSkinProducer
                        && getDrawMatchHash(m.Part).Equals(drawHash, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (partDraws.Count == 0)
        {
            return false;
        }

        // If DX11 had an IB-wide `[TextureOverride*IB] handling = skip` wrapper on this IB hash,
        // DX11 unconditionally skipped all uncovered subparts of this IB.
        if (analysis.IbWrapperHasUnconditionalSkipHashes is not null
            && partDraws.Any(m => analysis.IbWrapperHasUnconditionalSkipHashes.Contains(m.Draw.Dx11Hash)))
        {
            return false;
        }

        // Proof 1: A sibling draw on this IB transitively executes `drawindexed = auto` against the game's original IB.
        if (partDraws.Any(m => HasTransitiveDrawIndexedAuto(m.Draw.Body, callableBodies, new HashSet<string>(StringComparer.OrdinalIgnoreCase))))
        {
            return true;
        }

        // Proof 2: Every file-backed custom IB bound on this IB (top-level or in helper CommandLists) is append-only (minVertexIndex > 0),
        // proving indices 0..N-1 in the part's PreSkin VB preserve the original vanilla vertices.
        var customIbNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in partDraws)
        {
            if (!string.IsNullOrWhiteSpace(m.Draw.IndexResource)
                && !m.Draw.IndexResource.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                customIbNames.Add(m.Draw.IndexResource);
            }
            CollectTransitiveIbBindings(m.Draw.Body, callableBodies, customIbNames, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        if (customIbNames.Count == 0)
        {
            return false;
        }

        var checkedAnyFileIb = false;
        foreach (var ibName in customIbNames)
        {
            if (!allResources.TryGetValue(ibName, out var ibInfo)
                || !ibInfo.Kv.TryGetValue("filename", out var rawFile))
            {
                continue;
            }
            var ibVfs = vfs.ResolvePath(ibInfo.BaseDir, rawFile);
            if (ibVfs is null)
            {
                return false;
            }
            var ibBytes = vfs.ReadBytes(ibVfs);
            if (ibBytes.Length == 0)
            {
                continue;
            }
            var isR16 = ibInfo.Kv.TryGetValue("format", out var fmt)
                        && fmt.Contains("16", StringComparison.OrdinalIgnoreCase);
            if (ComputeMinVertexIndex(ibBytes, isR16) <= 0)
            {
                return false;
            }
            checkedAnyFileIb = true;
        }

        return checkedAnyFileIb;
    }

    private static bool HasTransitiveDrawIndexedAuto(
        string body,
        Dictionary<string, string> callableBodies,
        HashSet<string> visited)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        if (DrawIndexedAutoLineRegex.IsMatch(body)) return true;

        foreach (Match rm in HelperRunLineRegex.Matches(body))
        {
            var target = rm.Groups[1].Value.Trim();
            if (visited.Add(target)
                && callableBodies.TryGetValue(target, out var subBody)
                && HasTransitiveDrawIndexedAuto(subBody, callableBodies, visited))
            {
                return true;
            }
        }
        return false;
    }

    private static void CollectTransitiveIbBindings(
        string body,
        Dictionary<string, string> callableBodies,
        HashSet<string> outIbNames,
        HashSet<string> visited)
    {
        if (string.IsNullOrWhiteSpace(body)) return;
        foreach (Match im in IbResourceAssignLineRegex.Matches(body))
        {
            outIbNames.Add(im.Groups[1].Value.Trim());
        }
        foreach (Match rm in HelperRunLineRegex.Matches(body))
        {
            var target = rm.Groups[1].Value.Trim();
            if (visited.Add(target) && callableBodies.TryGetValue(target, out var subBody))
            {
                CollectTransitiveIbBindings(subBody, callableBodies, outIbNames, visited);
            }
        }
    }

    private static int ComputeMinVertexIndex(byte[] ibBytes, bool isR16)
    {
        var minIdx = int.MaxValue;
        if (isR16)
        {
            for (var o = 0; o + 2 <= ibBytes.Length; o += 2)
            {
                var v = BitConverter.ToUInt16(ibBytes, o);
                if (v < minIdx) minIdx = v;
                if (minIdx == 0) return 0;
            }
        }
        else
        {
            for (var o = 0; o + 4 <= ibBytes.Length; o += 4)
            {
                var v = BitConverter.ToUInt32(ibBytes, o);
                if (v < (uint)minIdx) minIdx = (int)Math.Min(v, int.MaxValue);
                if (minIdx == 0) return 0;
            }
        }
        return minIdx == int.MaxValue ? 0 : minIdx;
    }

    /// <summary>
    /// Scans all emitted sections (excluding <c>[Constants]</c> and <c>[ShaderRegex*]</c>) for local-namespace
    /// <c>$variable</c> tokens that the DX11 mod author forgot to declare in <c>[Constants]</c> (e.g. orphan <c>[Key*]</c>
    /// cycle variables tolerated by DX11 3DMigoto), and appends <c>global $var = 0</c> so the emitted INI is 100%
    /// self-consistent under <see cref="PortIniValidator"/> strict variable validation.
    /// </summary>
    private static void SynthesizeUndeclaredGlobalConstants(
        string emittedBodyText,
        HashSet<string> seenGlobals,
        List<string> extraConstantsLines)
    {
        foreach (var line in extraConstantsLines)
        {
            var gm = Dx11IniSyntax.GlobalDeclRegex.Match(line.Trim());
            if (gm.Success)
            {
                seenGlobals.Add(gm.Groups[1].Value);
            }
        }

        foreach (var (sName, sBody) in Dx11IniSyntax.ParseSections(emittedBodyText))
        {
            if (sName.Equals("Constants", StringComparison.OrdinalIgnoreCase)
                || sName.StartsWith("ShaderRegex", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var strippedSb = new StringBuilder(sBody.Length);
            foreach (var rawLine in sBody.Split(['\r', '\n']))
            {
                var semi = rawLine.IndexOf(';');
                var code = semi >= 0 ? rawLine[..semi] : rawLine;
                strippedSb.AppendLine(code);
            }
            var stripped = strippedSb.ToString();

            var locals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match lm in Regex.Matches(stripped, @"^[ \t]*local\s+(\$[A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                locals.Add(lm.Groups[1].Value);
            }

            foreach (Match vm in Regex.Matches(stripped, @"\$[A-Za-z_][A-Za-z0-9_]*"))
            {
                var varName = vm.Value;
                if (!locals.Contains(varName) && seenGlobals.Add(varName))
                {
                    extraConstantsLines.Add($"global {varName} = 0");
                }
            }
        }
    }
}
