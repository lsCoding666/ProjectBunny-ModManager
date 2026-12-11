using System.Text.Json;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed record ExtractedCapturePart(
    string SuggestedPartId,
    string DisplayName,
    string Dx12IbHash,
    IReadOnlyList<PartDrawRange> Ranges,
    PreSkinSignature? PreSkin,
    int TotalIndexCount,
    string? MainPixelShader,
    string? DiffuseDdsPath,
    bool IsAutoClassifiedFace);

public sealed record FrameCaptureExtractionResult(
    string CaptureDirectory,
    int TotalDrawCalls,
    int FilteredOutNonSkinned,
    int FilteredOutByBaselineDiff,
    IReadOnlyList<ExtractedCapturePart> Parts,
    IReadOnlyList<CharacterShaderFilterProfile> DetectedShaderFilters,
    IReadOnlyList<string> Notes);

public sealed class FrameProfileExtractorService
{
    public static readonly HashSet<string> KnownSkinningComputeShaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "0e413398e86f7c2d", // ZZZ 4-bone LBS GPU skinning CS
        "943a90d03368f560"  // ZZZ 1-bone GPU skinning CS
    };

    public static readonly HashSet<string> KnownFacePixelShaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "075576ea576f3608",
        "2be89314d8642787",
        "6edb4566066ba8fb"
    };

    public static readonly HashSet<string> KnownOutlinePixelShaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "cad3db915e063bfa",
        "6ca74992200d35ca"
    };

    private readonly CharacterProfileService _profileService;

    public FrameProfileExtractorService(CharacterProfileService? profileService = null)
    {
        _profileService = profileService ?? new CharacterProfileService();
    }

    public FrameCaptureExtractionResult ExtractFromCaptureDirectory(
        string captureDirectory,
        string? baselineCaptureDirectory = null)
    {
        var logPath = ResolveLogJsonlPath(captureDirectory);
        var captureRoot = Path.GetDirectoryName(logPath)!;

        // Optional Layer 1: Baseline A/B frame diff (removes shared background/NPC IBs).
        var baselineIbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(baselineCaptureDirectory))
        {
            var baseLog = ResolveLogJsonlPath(baselineCaptureDirectory);
            baselineIbs = CollectAllIbHashes(baseLog);
        }

        // Parse target frame events in a single streaming pass.
        var computeBindings = new Dictionary<(long CallIdx, string Cs), List<BindResRow>>();
        var iaBindings = new Dictionary<(long CallIdx, string Pso), List<BindIaRow>>();
        var pixelSrvs = new Dictionary<(long CallIdx, string Pso), List<BindResRow>>();
        var draws = new List<(long CallIdx, string Pso, int InstanceCount)>();

        foreach (var line in File.ReadLines(logPath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.Contains("\"BindIA\"", StringComparison.Ordinal)
                && !line.Contains("\"DrawIndexedInstanced\"", StringComparison.Ordinal)
                && !line.Contains("\"BindResource\"", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("func", out var funcProp)) continue;
                var func = funcProp.GetString();

                var callIdx = root.TryGetProperty("call_index", out var ci) && ci.TryGetInt64(out var ciVal) ? ciVal : -1;
                if (func == "DrawIndexedInstanced")
                {
                    var pso = GetStr(root, "pso") ?? string.Empty;
                    var inst = root.TryGetProperty("instance_count", out var ic) && ic.TryGetInt32(out var iv) ? iv : 1;
                    draws.Add((callIdx, pso, inst));
                }
                else if (func == "BindIA")
                {
                    var pso = GetStr(root, "pso") ?? string.Empty;
                    var key = (callIdx, pso);
                    if (!iaBindings.TryGetValue(key, out var list))
                    {
                        list = [];
                        iaBindings[key] = list;
                    }
                    list.Add(new BindIaRow(
                        GetStr(root, "role") ?? string.Empty,
                        GetInt(root, "slot"),
                        GetStr(root, "hunt_hash") ?? GetStr(root, "hash") ?? string.Empty,
                        GetInt(root, "start_index"),
                        GetInt(root, "index_count"),
                        GetStr(root, "ps") ?? "-",
                        GetStr(root, "producer_cs") ?? "-",
                        root.TryGetProperty("producer_call_index", out var pci) && pci.TryGetInt64(out var pv) ? pv : -1));
                }
                else if (func == "BindResource")
                {
                    var bind = GetStr(root, "bind") ?? string.Empty;
                    var kind = GetStr(root, "kind") ?? string.Empty;
                    if (bind == "compute_cbv_srv_uav" && root.TryGetProperty("dispatch_id", out _))
                    {
                        var cs = GetStr(root, "cs") ?? string.Empty;
                        var key = (callIdx, cs);
                        if (!computeBindings.TryGetValue(key, out var list))
                        {
                            list = [];
                            computeBindings[key] = list;
                        }
                        list.Add(new BindResRow(
                            kind,
                            GetInt(root, "reg"),
                            GetStr(root, "hash") ?? string.Empty,
                            GetInt(root, "structure_byte_stride"),
                            GetStr(root, "dim") ?? string.Empty));
                    }
                    else if (kind == "SRV" && root.TryGetProperty("draw_id", out _) && (GetStr(root, "dim") == "TEXTURE2D"))
                    {
                        var pso = GetStr(root, "pso") ?? string.Empty;
                        var key = (callIdx, pso);
                        if (!pixelSrvs.TryGetValue(key, out var list))
                        {
                            list = [];
                            pixelSrvs[key] = list;
                        }
                        list.Add(new BindResRow(
                            kind,
                            GetInt(root, "reg"),
                            GetStr(root, "hash") ?? string.Empty,
                            0,
                            "TEXTURE2D"));
                    }
                }
            }
            catch
            {
                // Skip malformed JSON line.
            }
        }

        // Index deduped/*.dds files for thumbnail lookup by texture hash.
        var dedupedDdsByHash = IndexDedupedDds(captureRoot);

        // Layer 2 & 3: Filter by skinning CS (plus Face PS fallback) and deduplicate multi-pass draws.
        var byIb = new Dictionary<string, IbAccumulator>(StringComparer.OrdinalIgnoreCase);
        var detectedFilters = new Dictionary<string, CharacterShaderFilterProfile>(StringComparer.OrdinalIgnoreCase);
        var filteredNonSkinned = 0;
        var filteredByBaseline = 0;

        foreach (var (callIdx, pso, instCount) in draws)
        {
            if (!iaBindings.TryGetValue((callIdx, pso), out var slots)) continue;
            var ib = slots.FirstOrDefault(s => s.Role == "IB");
            if (ib is null || string.IsNullOrWhiteSpace(ib.Hash) || ib.Hash == "-") continue;

            var vb0 = slots.FirstOrDefault(s => s.Role == "VB" && s.Slot == 0);
            var prodCs = vb0?.ProducerCs ?? "-";
            var isSkinned = KnownSkinningComputeShaders.Contains(prodCs);
            var isFacePs = KnownFacePixelShaders.Contains(ib.Ps);

            if (!isSkinned && !isFacePs)
            {
                filteredNonSkinned++;
                continue;
            }

            if (baselineIbs.Contains(ib.Hash))
            {
                filteredByBaseline++;
                continue;
            }

            // Record detected face/outline ShaderFilters.
            if (KnownFacePixelShaders.Contains(ib.Ps) && !detectedFilters.ContainsKey(ib.Ps))
            {
                detectedFilters[ib.Ps] = new CharacterShaderFilterProfile(
                    $"ShaderOverride_PS_Face_{ib.Ps[..6]}",
                    ib.Ps.ToLowerInvariant(),
                    3,
                    "自动检测到的面部主色通道 (ps-t3)");
            }
            else if (KnownOutlinePixelShaders.Contains(ib.Ps) && !detectedFilters.ContainsKey(ib.Ps))
            {
                var fi = ib.Ps.Equals("cad3db915e063bfa", StringComparison.OrdinalIgnoreCase) ? 4 : 2;
                detectedFilters[ib.Ps] = new CharacterShaderFilterProfile(
                    fi == 4 ? "ShaderOverride_PS_FaceOutline" : "ShaderOverride_PS_CharOutline",
                    ib.Ps.ToLowerInvariant(),
                    fi,
                    "自动检测到的轮廓/阴影通道");
            }

            if (!byIb.TryGetValue(ib.Hash, out var acc))
            {
                acc = new IbAccumulator(ib.Hash.ToLowerInvariant());
                byIb[ib.Hash] = acc;
            }

            // Record draw range (deduped by firstIndex + indexCount).
            if (ib.IndexCount > 0)
            {
                acc.Ranges[(ib.StartIndex, ib.IndexCount)] = Math.Max(1, instCount);
            }

            // Prefer main color pass PS (not "-" depth pass, not outline pass).
            if (ib.Ps != "-" && !KnownOutlinePixelShaders.Contains(ib.Ps))
            {
                if (string.IsNullOrEmpty(acc.MainPs) || KnownFacePixelShaders.Contains(ib.Ps))
                {
                    acc.MainPs = ib.Ps.ToLowerInvariant();
                }

                // Look up ps-t3 diffuse texture hash for preview thumbnail.
                if (acc.DiffuseDdsPath is null
                    && pixelSrvs.TryGetValue((callIdx, pso), out var srvs))
                {
                    var t3 = srvs.FirstOrDefault(s => s.Reg == 3 && !string.IsNullOrWhiteSpace(s.Hash) && s.Hash != "-");
                    if (t3 is not null && dedupedDdsByHash.TryGetValue(t3.Hash, out var ddsFile))
                    {
                        acc.DiffuseDdsPath = ddsFile;
                    }
                }
            }

            if (KnownFacePixelShaders.Contains(ib.Ps))
            {
                acc.IsFace = true;
            }

            // Resolve PreSkin signature from producer dispatch.
            if (isSkinned && acc.PreSkin is null && vb0 is not null && vb0.ProducerCallIndex >= 0)
            {
                if (computeBindings.TryGetValue((vb0.ProducerCallIndex, prodCs), out var csRows))
                {
                    var t0 = csRows.FirstOrDefault(r => r.Kind == "SRV" && r.Reg == 0);
                    var t1 = csRows.FirstOrDefault(r => r.Kind == "SRV" && r.Reg == 1);
                    if (t0 is not null && !string.IsNullOrWhiteSpace(t0.Hash) && t0.Hash != "-")
                    {
                        var stride = prodCs.Equals("943a90d03368f560", StringComparison.OrdinalIgnoreCase)
                            ? 4
                            : (t1 is not null && t1.Stride > 0 ? t1.Stride : 32);
                        acc.PreSkin = new PreSkinSignature(
                            prodCs.ToLowerInvariant(),
                            t0.Hash.ToLowerInvariant(),
                            (t1?.Hash ?? string.Empty).ToLowerInvariant(),
                            PaletteSrvSlot: 2,
                            BlendStride: stride,
                            ThreadsX: 64);
                    }
                }
            }
        }

        // Layer 4: Auto semantic classification (Face -> Body -> Hair/Legs -> Accessories).
        var orderedAccs = byIb.Values
            .OrderByDescending(a => a.Ranges.Keys.Sum(r => r.Count))
            .ToList();

        var extractedParts = new List<ExtractedCapturePart>();
        var nonFaceRank = 0;
        var faceRank = 0;

        foreach (var acc in orderedAccs)
        {
            var totalIndices = acc.Ranges.Keys.Sum(r => r.Count);
            string suggestedId;
            string displayName;

            if (string.Equals(acc.MainPs, "f1daca099b1e665c", StringComparison.OrdinalIgnoreCase)
                && !extractedParts.Any(p => p.SuggestedPartId == "FaceShadow"))
            {
                suggestedId = "FaceShadow";
                displayName = "刘海阴影 (FaceShadow)";
            }
            else if (acc.IsFace)
            {
                faceRank++;
                if (faceRank == 1)
                {
                    suggestedId = "Face";
                    displayName = "面部/妆容 (Face)";
                }
                else if (totalIndices <= 1500 && !extractedParts.Any(p => p.SuggestedPartId == "EyeBrows"))
                {
                    suggestedId = "EyeBrows";
                    displayName = "眉毛/眼部细节 (EyeBrows)";
                }
                else
                {
                    suggestedId = $"Face{faceRank}";
                    displayName = $"面部子件 ({suggestedId})";
                }
            }
            else
            {
                nonFaceRank++;
                if (nonFaceRank == 1)
                {
                    suggestedId = "Body";
                    displayName = "主体 (Body)";
                }
                else if (nonFaceRank == 2)
                {
                    suggestedId = totalIndices >= 38000 ? "Legs" : "Hair";
                    displayName = totalIndices >= 38000 ? "腿部/下装 (Legs)" : "头发 (Hair)";
                }
                else if (nonFaceRank == 3 && !extractedParts.Any(p => p.SuggestedPartId == "Hair"))
                {
                    suggestedId = "Hair";
                    displayName = "头发 (Hair)";
                }
                else
                {
                    suggestedId = $"Part{nonFaceRank}";
                    displayName = acc.PreSkin?.BlendStride == 4
                        ? $"1-bone 配件 ({suggestedId})"
                        : $"配件/部件 ({suggestedId})";
                }
            }

            var ranges = acc.Ranges
                .OrderBy(kv => kv.Key.First)
                .Select((kv, idx) => new PartDrawRange(
                    $"{suggestedId}{(char)('A' + idx)}",
                    kv.Key.First,
                    kv.Key.Count,
                    kv.Value))
                .ToList();

            extractedParts.Add(new ExtractedCapturePart(
                suggestedId,
                displayName,
                acc.IbHash,
                ranges,
                acc.PreSkin,
                totalIndices,
                acc.MainPs,
                acc.DiffuseDdsPath,
                acc.IsFace));
        }

        var notes = new List<string>
        {
            $"共扫描 {draws.Count} 条 DrawIndexed，已自动过滤 {filteredNonSkinned} 条非蒙皮场景/UI/特效绘制，保留 {extractedParts.Count} 个纯净角色部件。"
        };
        if (filteredByBaseline > 0)
        {
            notes.Add($"双帧差分已额外剔除 {filteredByBaseline} 条与对照帧共享的背景绘制。");
        }

        return new FrameCaptureExtractionResult(
            captureRoot,
            draws.Count,
            filteredNonSkinned,
            filteredByBaseline,
            extractedParts,
            detectedFilters.Values.ToList(),
            notes);
    }

    /// <summary>
    /// Merges or replaces captured parts into a (Character, Skin) profile
    /// while preserving curated KnownDx11Hashes / KnownDx11VbHashes / TextureSlotMap for matching DX12 IB hashes.
    /// </summary>
    public CharacterProfile MergeAndSaveCapturedSkin(
        string characterId,
        string characterDisplayName,
        string skinId,
        string skinDisplayName,
        string gameVersion,
        IReadOnlyList<CharacterPartProfile> capturedParts,
        IReadOnlyList<CharacterShaderFilterProfile>? capturedShaderFilters = null,
        string? outputDirectory = null,
        bool replaceExistingParts = false)
    {
        var regChar = ZzzCharacterRegistry.Resolve(characterId) ?? ZzzCharacterRegistry.Resolve(characterDisplayName);
        var normCharId = regChar?.Id ?? CharacterProfileService.NormalizeId(characterId);
        var normSkinId = CharacterProfileService.NormalizeId(skinId);
        var existingSkin = _profileService.GetSkin(normCharId, normSkinId);
        var existingByIb = (existingSkin?.Parts ?? [])
            .GroupBy(p => p.Dx12IbHash, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var mergedParts = replaceExistingParts
            ? new List<CharacterPartProfile>()
            : existingSkin?.Parts.ToList() ?? [];

        foreach (var incoming in capturedParts)
        {
            var existingIdx = mergedParts.FindIndex(p =>
                p.Dx12IbHash.Equals(incoming.Dx12IbHash, StringComparison.OrdinalIgnoreCase));

            if (existingIdx >= 0)
            {
                var old = mergedParts[existingIdx];
                // Preserve existing DX11 hashes, VB hashes, and custom slot map while refreshing ranges & PreSkin!
                var mergedRanges = old.Ranges.Count >= incoming.Ranges.Count ? old.Ranges : incoming.Ranges;
                mergedParts[existingIdx] = old with
                {
                    PartId = string.IsNullOrWhiteSpace(incoming.PartId) ? old.PartId : incoming.PartId,
                    DisplayName = string.IsNullOrWhiteSpace(incoming.DisplayName) ? old.DisplayName : incoming.DisplayName,
                    Ranges = mergedRanges,
                    PreSkin = incoming.PreSkin ?? old.PreSkin
                };
            }
            else
            {
                // Avoid duplicate PartId collisions when adding a new part.
                var uniqueId = incoming.PartId;
                var suffix = 2;
                while (mergedParts.Any(p => p.PartId.Equals(uniqueId, StringComparison.OrdinalIgnoreCase)))
                {
                    uniqueId = $"{incoming.PartId}{suffix++}";
                }

                // Even in replace mode, carry forward curated DX11 mappings if this IB already existed in the skin.
                var partToAdd = incoming with { PartId = uniqueId };
                if (replaceExistingParts && existingByIb.TryGetValue(incoming.Dx12IbHash, out var prev))
                {
                    partToAdd = partToAdd with
                    {
                        KnownDx11Hashes = incoming.KnownDx11Hashes is { Count: > 0 } ? incoming.KnownDx11Hashes : prev.KnownDx11Hashes,
                        KnownDx11VbHashes = incoming.KnownDx11VbHashes is { Count: > 0 } ? incoming.KnownDx11VbHashes : prev.KnownDx11VbHashes,
                        TextureSlotMap = incoming.TextureSlotMap ?? prev.TextureSlotMap
                    };
                }

                mergedParts.Add(partToAdd);
            }
        }

        // Merge or replace shader filters by ShaderHash.
        var filterMap = new Dictionary<string, CharacterShaderFilterProfile>(StringComparer.OrdinalIgnoreCase);
        if (!replaceExistingParts && existingSkin?.ShaderFilters is not null)
        {
            foreach (var sf in existingSkin.ShaderFilters) filterMap[sf.ShaderHash] = sf;
        }
        if (capturedShaderFilters is not null)
        {
            foreach (var sf in capturedShaderFilters)
            {
                if (!filterMap.ContainsKey(sf.ShaderHash))
                {
                    filterMap[sf.ShaderHash] = sf;
                }
            }
        }
        if (filterMap.Count == 0 && existingSkin?.ShaderFilters is not null)
        {
            foreach (var sf in existingSkin.ShaderFilters) filterMap[sf.ShaderHash] = sf;
        }

        var mergedAliases = (existingSkin?.Aliases ?? [normSkinId, skinDisplayName])
            .Concat([normSkinId, skinDisplayName])
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var finalSkin = new CharacterSkinProfile(
            normSkinId,
            string.IsNullOrWhiteSpace(skinDisplayName) ? existingSkin?.DisplayName ?? normSkinId : skinDisplayName.Trim(),
            mergedAliases,
            string.IsNullOrWhiteSpace(gameVersion) ? existingSkin?.GameVersion ?? "3.4.0" : gameVersion.Trim(),
            mergedParts,
            filterMap.Count > 0 ? filterMap.Values.ToList() : null);

        return _profileService.SaveExtractedSkin(
            normCharId,
            characterDisplayName,
            finalSkin,
            outputDirectory: outputDirectory);
    }

    private static string ResolveLogJsonlPath(string pathOrDir)
    {
        var full = Path.GetFullPath(pathOrDir);
        if (File.Exists(full)) return full;
        var candidate = Path.Combine(full, "log.jsonl");
        if (File.Exists(candidate)) return candidate;
        throw new InvalidOperationException($"在抓帧目录中找不到 log.jsonl：{pathOrDir}");
    }

    private static HashSet<string> CollectAllIbHashes(string logPath)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(logPath))
        {
            if (!line.Contains("\"BindIA\"", StringComparison.Ordinal) || !line.Contains("\"IB\"", StringComparison.Ordinal))
            {
                continue;
            }
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (GetStr(root, "func") == "BindIA" && GetStr(root, "role") == "IB")
                {
                    var h = GetStr(root, "hunt_hash") ?? GetStr(root, "hash");
                    if (!string.IsNullOrWhiteSpace(h) && h != "-") set.Add(h);
                }
            }
            catch { }
        }
        return set;
    }

    private static Dictionary<string, string> IndexDedupedDds(string captureRoot)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dedupedDir = Path.Combine(captureRoot, "deduped");
        if (!Directory.Exists(dedupedDir)) return map;

        foreach (var file in Directory.EnumerateFiles(dedupedDir, "*.dds", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var dash = name.IndexOf('-');
            var hash = dash > 0 ? name[..dash] : name;
            if (hash.Length >= 8 && !map.ContainsKey(hash))
            {
                map[hash] = file;
            }
        }
        return map;
    }

    private static string? GetStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int GetInt(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.TryGetInt32(out var n) ? n : 0;

    private sealed record BindIaRow(string Role, int Slot, string Hash, int StartIndex, int IndexCount, string Ps, string ProducerCs, long ProducerCallIndex);
    private sealed record BindResRow(string Kind, int Reg, string Hash, int Stride, string Dim);

    private sealed class IbAccumulator(string ibHash)
    {
        public string IbHash { get; } = ibHash;
        public Dictionary<(int First, int Count), int> Ranges { get; } = [];
        public PreSkinSignature? PreSkin { get; set; }
        public string MainPs { get; set; } = string.Empty;
        public string? DiffuseDdsPath { get; set; }
        public bool IsFace { get; set; }
    }
}
