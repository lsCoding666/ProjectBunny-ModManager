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
    bool IsAutoClassifiedFace,
    IReadOnlyList<string>? KnownDx11Hashes = null,
    IReadOnlyList<string>? KnownDx11VbHashes = null,
    Dictionary<string, List<string>>? KnownDx11TextureHashes = null,
    bool? HasCensorSlotOffset = null,
    Dictionary<string, TextureSlotLayout>? Dx12SlotLayouts = null)
{
    public CharacterPartProfile ToPartProfile(string? partIdOverride = null)
    {
        var pid = string.IsNullOrWhiteSpace(partIdOverride) ? SuggestedPartId : partIdOverride.Trim();
        var ranges = Ranges
            .Select((rng, idx) => rng with { SubpartName = $"{pid}{(char)('A' + idx)}" })
            .ToList();
        return new CharacterPartProfile(
            pid,
            pid == SuggestedPartId ? DisplayName : pid,
            Dx12IbHash,
            ranges,
            PreSkin,
            KnownDx11Hashes is { Count: > 0 } ? KnownDx11Hashes : null,
            KnownDx11VbHashes is { Count: > 0 } ? KnownDx11VbHashes : null,
            TextureSlotMap: null,
            KnownDx11TextureHashes is { Count: > 0 } ? KnownDx11TextureHashes : null,
            HasCensorSlotOffset: HasCensorSlotOffset,
            Dx12SlotLayouts: Dx12SlotLayouts is { Count: > 0 } ? Dx12SlotLayouts : null);
    }
}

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
        "0ddfde86216bfbee", // ZZZ 2-bone LBS GPU skinning CS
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
                            GetStr(root, "dim") ?? string.Empty,
                            GetInt(root, "num_elements"),
                            root.TryGetProperty("buffer_view_bytes", out var bvb) && bvb.TryGetInt64(out var bvbVal) ? bvbVal : 0L));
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

            if (ib.StartIndex == 0 && ib.IndexCount <= 6
                && CharacterProfileService.IsSharedPostProcessQuadIbHash(ib.Hash))
            {
                filteredNonSkinned++;
                continue;
            }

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

                // Look up ps-t2..6 texture hashes for preview thumbnail + DX11 texture hash bridge.
                if (pixelSrvs.TryGetValue((callIdx, pso), out var srvs))
                {
                    foreach (var srv in srvs)
                    {
                        if (srv.Reg is >= 2 and <= 6 && !string.IsNullOrWhiteSpace(srv.Hash) && srv.Hash != "-")
                        {
                            acc.AddDx11TextureHash($"ps-t{srv.Reg}", srv.Hash);
                            if (srv.Reg == 3 && ib.IndexCount > 0)
                            {
                                acc.RangeDiffuseHashes.TryAdd((ib.StartIndex, ib.IndexCount), srv.Hash.ToLowerInvariant());
                            }
                        }
                    }

                    if (acc.DiffuseDdsPath is null)
                    {
                        var t3 = srvs.FirstOrDefault(s => s.Reg == 3 && !string.IsNullOrWhiteSpace(s.Hash) && s.Hash != "-");
                        if (t3 is not null && dedupedDdsByHash.TryGetValue(t3.Hash, out var ddsFile))
                        {
                            acc.DiffuseDdsPath = ddsFile;
                        }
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
                    var t2 = csRows.FirstOrDefault(r => r.Kind == "SRV" && r.Reg == 2);
                    if (t0 is not null && !string.IsNullOrWhiteSpace(t0.Hash) && t0.Hash != "-")
                    {
                        var stride = prodCs.Equals("943a90d03368f560", StringComparison.OrdinalIgnoreCase)
                            ? 4
                            : (t1 is not null && t1.Stride > 0 ? t1.Stride : 32);
                        var posStride = t0.Stride > 0 ? t0.Stride : 40;
                        int? origVerts = t0.NumElements > 0
                            ? t0.NumElements
                            : (t0.ViewBytes >= posStride ? (int)(t0.ViewBytes / posStride) : null);
                        int? boneCount = t2 is null
                            ? null
                            : (t2.NumElements > 0
                                ? t2.NumElements
                                : (t2.Stride > 0 && t2.ViewBytes >= t2.Stride ? (int)(t2.ViewBytes / t2.Stride) : null));
                        acc.PreSkin = new PreSkinSignature(
                            prodCs.ToLowerInvariant(),
                            t0.Hash.ToLowerInvariant(),
                            (t1?.Hash ?? string.Empty).ToLowerInvariant(),
                            PaletteSrvSlot: 2,
                            BlendStride: stride,
                            ThreadsX: 64,
                            BoneCount: boneCount,
                            OriginalVertexCount: origVerts);
                    }
                }
            }
        }

        // Layer 4: Auto semantic classification (Face -> Body -> Hair/Legs -> Accessories).
        var extractedParts = ClassifyExtractedParts(byIb);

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

    public FrameCaptureExtractionResult ExtractFromSkinProbeFile(
        string probeJsonPath,
        string? baselinePath = null)
    {
        var full = Path.GetFullPath(probeJsonPath);
        if (!File.Exists(full))
        {
            throw new InvalidOperationException($"找不到运行时蒙皮探针文件：{probeJsonPath}");
        }

        var json = File.ReadAllText(full);
        string? baselineJson = null;
        string? baselineCaptureDir = null;
        if (!string.IsNullOrWhiteSpace(baselinePath))
        {
            var baseFull = Path.GetFullPath(baselinePath);
            if (File.Exists(baseFull) && baseFull.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                baselineJson = File.ReadAllText(baseFull);
            }
            else
            {
                baselineCaptureDir = baseFull;
            }
        }

        return ExtractFromSkinProbeJson(json, sourceLabel: full, baselineProbeJson: baselineJson, baselineCaptureDirectory: baselineCaptureDir);
    }

    public FrameCaptureExtractionResult ExtractFromSkinProbeJson(
        string probeJson,
        string sourceLabel = "skin-probe",
        string? baselineProbeJson = null,
        string? baselineCaptureDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(probeJson))
        {
            throw new InvalidOperationException("运行时蒙皮探针 JSON 为空。");
        }

        var baselineIbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(baselineProbeJson))
        {
            foreach (var ib in CollectSkinProbeIbHashes(baselineProbeJson))
            {
                baselineIbs.Add(ib);
            }
        }
        if (!string.IsNullOrWhiteSpace(baselineCaptureDirectory))
        {
            var baseLog = ResolveLogJsonlPath(baselineCaptureDirectory);
            foreach (var ib in CollectAllIbHashes(baseLog))
            {
                baselineIbs.Add(ib);
            }
        }

        using var doc = JsonDocument.Parse(probeJson);
        var root = doc.RootElement;

        // Parse Phase 2 static DXIL/DXBC shader layouts: psHash -> Texture2D SRV slots.
        var shaderTex2dSlots = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("shader_layouts", out var layoutsProp) && layoutsProp.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in layoutsProp.EnumerateObject())
            {
                var set = new HashSet<int>();
                if (prop.Value.TryGetProperty("srv_texture2d_slots", out var slotsProp) && slotsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in slotsProp.EnumerateArray())
                    {
                        if (s.TryGetInt32(out var slot)) set.Add(slot);
                    }
                }
                shaderTex2dSlots[prop.Name] = set;
            }
        }

        // Parse Phase 1 PreSkin entries.
        var preskinsById = new Dictionary<int, ProbePreSkinRow>();
        var paletteProducers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("preskins", out var preskinsProp) && preskinsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var psEl in preskinsProp.EnumerateArray())
            {
                var id = GetInt(psEl, "id");
                var cs = GetStr(psEl, "cs") ?? string.Empty;

                int? posSlot = null, blendSlot = null, palSlot = null;
                var blendStride = 0;
                if (psEl.TryGetProperty("inferred", out var inf) && inf.ValueKind == JsonValueKind.Object)
                {
                    posSlot = GetNullableInt(inf, "position_slot");
                    blendSlot = GetNullableInt(inf, "blend_slot");
                    palSlot = GetNullableInt(inf, "palette_slot");
                    blendStride = GetInt(inf, "blend_stride");
                }

                var srvBySlot = new Dictionary<int, (string Hash, int Stride, int Elements)>();
                if (psEl.TryGetProperty("srvs", out var srvsProp) && srvsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var srvEl in srvsProp.EnumerateArray())
                    {
                        var slot = GetInt(srvEl, "slot");
                        var hash = GetStr(srvEl, "hash") ?? string.Empty;
                        var stride = GetInt(srvEl, "stride");
                        var elements = GetInt(srvEl, "elements");
                        srvBySlot[slot] = (hash, stride, elements);
                    }
                }

                var effPosSlot = posSlot ?? 0;
                var effBlendSlot = blendSlot ?? 1;
                var effPalSlot = palSlot ?? 2;
                srvBySlot.TryGetValue(effPosSlot, out var posEntry);
                srvBySlot.TryGetValue(effBlendSlot, out var blendEntry);
                srvBySlot.TryGetValue(effPalSlot, out var palEntry);

                if (blendStride <= 0)
                {
                    blendStride = cs.Equals("943a90d03368f560", StringComparison.OrdinalIgnoreCase)
                        ? 4
                        : (blendEntry.Stride > 0 ? blendEntry.Stride : 32);
                }

                string? producerCs = null;
                if (psEl.TryGetProperty("palette_producer", out var prodEl) && prodEl.ValueKind == JsonValueKind.Object)
                {
                    producerCs = GetStr(prodEl, "cs");
                    if (!string.IsNullOrWhiteSpace(producerCs))
                    {
                        paletteProducers.Add(producerCs);
                    }
                }

                var dx11VbHashes = new List<string>();
                if (psEl.TryGetProperty("dx11_hashes", out var dx11El) && dx11El.ValueKind == JsonValueKind.Object)
                {
                    AppendHashArray(dx11El, "blend", dx11VbHashes);
                    AppendHashArray(dx11El, "vlr", dx11VbHashes);
                    AppendHashArray(dx11El, "position", dx11VbHashes);
                }

                var origVerts = posEntry.Elements > 0 ? posEntry.Elements : (int?)null;
                if (origVerts is int ov && ov > 0)
                {
                    foreach (var vlrHash in Dx11HashCalculator.ComputeVertexLimitRaiseHashes(ov, 40))
                    {
                        if (!dx11VbHashes.Contains(vlrHash, StringComparer.OrdinalIgnoreCase))
                        {
                            dx11VbHashes.Add(vlrHash);
                        }
                    }
                }

                preskinsById[id] = new ProbePreSkinRow(
                    id,
                    cs,
                    posEntry.Hash ?? string.Empty,
                    blendEntry.Hash ?? string.Empty,
                    effPalSlot,
                    blendStride,
                    posSlot.HasValue && blendSlot.HasValue,
                    producerCs,
                    palEntry.Elements > 0 ? palEntry.Elements : null,
                    origVerts,
                    dx11VbHashes);
            }
        }

        var byIb = new Dictionary<string, IbAccumulator>(StringComparer.OrdinalIgnoreCase);
        var detectedFilters = new Dictionary<string, CharacterShaderFilterProfile>(StringComparer.OrdinalIgnoreCase);
        var totalDraws = 0;
        var filteredNonSkinned = 0;
        var filteredByBaseline = 0;

        if (root.TryGetProperty("draws", out var drawsProp) && drawsProp.ValueKind == JsonValueKind.Array)
        {
            var maxCountByIb = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var drawEl in drawsProp.EnumerateArray())
            {
                if (!drawEl.TryGetProperty("ib", out var ibEl) || ibEl.ValueKind != JsonValueKind.Object) continue;
                var h = GetStr(ibEl, "hash");
                if (string.IsNullOrWhiteSpace(h) || h == "-") continue;
                var cnt = GetInt(drawEl, "count");
                if (!maxCountByIb.TryGetValue(h, out var prev) || cnt > prev)
                {
                    maxCountByIb[h] = cnt;
                }
            }

            foreach (var drawEl in drawsProp.EnumerateArray())
            {
                totalDraws++;
                if (!drawEl.TryGetProperty("ib", out var ibEl) || ibEl.ValueKind != JsonValueKind.Object) continue;
                var ibHash = GetStr(ibEl, "hash") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(ibHash) || ibHash == "-") continue;

                var firstIndex = GetInt(drawEl, "first");
                var indexCount = GetInt(drawEl, "count");
                var ibViewBytes = ibEl.TryGetProperty("view_bytes", out var vbEl) && vbEl.TryGetInt64(out var vbVal) ? vbVal : 0L;
                if (firstIndex == 0 && indexCount <= 6)
                {
                    if (CharacterProfileService.IsSharedPostProcessQuadIbHash(ibHash)
                        || (ibViewBytes >= 65536 && maxCountByIb.TryGetValue(ibHash, out var maxCnt) && maxCnt <= 6))
                    {
                        filteredNonSkinned++;
                        continue;
                    }
                }
                var instCount = Math.Max(1, GetInt(drawEl, "instances"));
                var psHash = GetStr(drawEl, "ps") ?? string.Empty;
                var preskinId = GetNullableInt(drawEl, "preskin_id");

                ProbePreSkinRow? linked = null;
                if (preskinId.HasValue && preskinsById.TryGetValue(preskinId.Value, out var foundPs))
                {
                    linked = foundPs;
                }

                var knownSkinningCs = GlobalShaderCatalogService.Default.GetAllKnownSkinningCsHashes();
                var isSkinned = linked is not null
                    && (KnownSkinningComputeShaders.Contains(linked.Cs)
                        || knownSkinningCs.Contains(linked.Cs)
                        || linked.HasInferredGeometrySlots);
                var knownFacePs = GlobalShaderCatalogService.Default.GetPixelShaderHashesByFilterIndex(3);
                var isFacePs = !string.IsNullOrWhiteSpace(psHash)
                    && (KnownFacePixelShaders.Contains(psHash) || knownFacePs.Contains(psHash));

                if (!isSkinned && !isFacePs)
                {
                    filteredNonSkinned++;
                    continue;
                }

                if (baselineIbs.Contains(ibHash))
                {
                    filteredByBaseline++;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(psHash))
                {
                    if (KnownFacePixelShaders.Contains(psHash) && !detectedFilters.ContainsKey(psHash))
                    {
                        detectedFilters[psHash] = new CharacterShaderFilterProfile(
                            $"ShaderOverride_PS_Face_{psHash[..Math.Min(6, psHash.Length)]}",
                            psHash.ToLowerInvariant(),
                            3,
                            "静态 DXIL 反射 + 面部主色通道 (ps-t3)");
                    }
                    else if (KnownOutlinePixelShaders.Contains(psHash) && !detectedFilters.ContainsKey(psHash))
                    {
                        var fi = psHash.Equals("cad3db915e063bfa", StringComparison.OrdinalIgnoreCase) ? 4 : 2;
                        detectedFilters[psHash] = new CharacterShaderFilterProfile(
                            fi == 4 ? "ShaderOverride_PS_FaceOutline" : "ShaderOverride_PS_CharOutline",
                            psHash.ToLowerInvariant(),
                            fi,
                            "静态 DXIL 反射 + 轮廓/阴影通道");
                    }
                }

                if (!byIb.TryGetValue(ibHash, out var acc))
                {
                    acc = new IbAccumulator(ibHash.ToLowerInvariant());
                    byIb[ibHash] = acc;
                }

                if (indexCount > 0)
                {
                    acc.Ranges[(firstIndex, indexCount)] = instCount;
                }

                if (!string.IsNullOrWhiteSpace(psHash))
                {
                    acc.ObservedPsHashes.Add(psHash.ToLowerInvariant());
                    if (!KnownOutlinePixelShaders.Contains(psHash))
                    {
                        var curSlots = shaderTex2dSlots.TryGetValue(psHash, out var sNew) ? sNew.Count : 0;
                        var prevSlots = !string.IsNullOrEmpty(acc.MainPs) && shaderTex2dSlots.TryGetValue(acc.MainPs, out var sOld)
                            ? sOld.Count
                            : -1;
                        if (string.IsNullOrEmpty(acc.MainPs)
                            || KnownFacePixelShaders.Contains(psHash)
                            || (!KnownFacePixelShaders.Contains(acc.MainPs) && curSlots > prevSlots))
                        {
                            acc.MainPs = psHash.ToLowerInvariant();
                        }
                    }

                    if (KnownFacePixelShaders.Contains(psHash))
                    {
                        acc.IsFace = true;
                    }
                }

                if (isSkinned && acc.PreSkin is null && linked is not null && !string.IsNullOrWhiteSpace(linked.T0Hash))
                {
                    acc.PreSkin = new PreSkinSignature(
                        linked.Cs.ToLowerInvariant(),
                        linked.T0Hash.ToLowerInvariant(),
                        linked.T1Hash.ToLowerInvariant(),
                        PaletteSrvSlot: linked.PaletteSlot,
                        BlendStride: linked.BlendStride,
                        ThreadsX: 64,
                        BoneCount: linked.BoneCount,
                        OriginalVertexCount: linked.OriginalVertexCount);
                }

                if (linked?.Dx11VbHashes is { Count: > 0 })
                {
                    foreach (var h in linked.Dx11VbHashes) acc.AddDx11VbHash(h);
                }

                AppendHashArray(drawEl, "dx11_ib_hashes", acc.Dx11IbHashes);
                AppendHashArray(drawEl, "dx11_vb1_hashes", acc.Dx11VbHashes);

                if (string.IsNullOrWhiteSpace(psHash) || !KnownOutlinePixelShaders.Contains(psHash))
                {
                    if (drawEl.TryGetProperty("dx11_textures", out var texArr) && texArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var texEl in texArr.EnumerateArray())
                        {
                            var slot = GetInt(texEl, "slot");
                            if (slot is < 2 or > 7) continue;
                            var tmp = new List<string>();
                            AppendHashArray(texEl, "hashes", tmp);
                            foreach (var th in tmp)
                            {
                                acc.AddDx11TextureHash($"ps-t{slot}", th);
                            }
                            if (slot == 3 && tmp.Count > 0 && indexCount > 0)
                            {
                                acc.RangeDiffuseHashes.TryAdd((firstIndex, indexCount), tmp[0].ToLowerInvariant());
                            }
                        }
                    }

                    if (!isFacePs && drawEl.TryGetProperty("ps_srvs", out var psSrvsEl) && psSrvsEl.ValueKind == JsonValueKind.Array)
                    {
                        TryObservePsSrvsLayout(acc, psSrvsEl);
                    }
                }
            }
        }

        // Phase 2 enhancement: on Face IBs, detect any additional unknown FaceOutline PS via PSV0 slot signature (t2/t3 without t4/t5).
        foreach (var acc in byIb.Values.Where(a => a.IsFace))
        {
            foreach (var psHash in acc.ObservedPsHashes)
            {
                if (detectedFilters.ContainsKey(psHash)) continue;
                if (shaderTex2dSlots.TryGetValue(psHash, out var slots)
                    && slots.Contains(2) && !slots.Contains(4) && !slots.Contains(5))
                {
                    detectedFilters[psHash] = new CharacterShaderFilterProfile(
                        $"ShaderOverride_PS_FaceOutline_{psHash[..Math.Min(6, psHash.Length)]}",
                        psHash,
                        4,
                        "静态 DXIL 反射推断的面部轮廓通道 (ps-t2)");
                }
            }
        }

        var extractedParts = ClassifyExtractedParts(byIb);

        var notes = new List<string>
        {
            $"免重启运行时探针共扫描 {totalDraws} 条去重绘制、{preskinsById.Count} 个蒙皮 PreSkin、{shaderTex2dSlots.Count} 个静态着色器布局，保留 {extractedParts.Count} 个纯净角色部件。"
        };
        if (filteredByBaseline > 0)
        {
            notes.Add($"对照差分已额外剔除 {filteredByBaseline} 条与对照探针共享的绘制。");
        }
        if (paletteProducers.Count > 0)
        {
            notes.Add($"检测到前置骨骼/裙摆解算 CS（palette_producer）：{string.Join(", ", paletteProducers)}。");
        }

        return new FrameCaptureExtractionResult(
            sourceLabel,
            totalDraws,
            filteredNonSkinned,
            filteredByBaseline,
            extractedParts,
            detectedFilters.Values.ToList(),
            notes);
    }

    private static List<ExtractedCapturePart> ClassifyExtractedParts(Dictionary<string, IbAccumulator> byIb)
    {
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

            var orderedEntries = acc.Ranges
                .OrderBy(kv => kv.Key.First)
                .Select((kv, idx) => (SubpartName: $"{suggestedId}{(char)('A' + idx)}", kv.Key.First, kv.Key.Count, Instances: kv.Value))
                .ToList();

            // Phase 2.4: Auto-derive MaterialGroup for multi-range parts when per-draw vanilla ps-t3 hashes are observed.
            Dictionary<string, string>? groupByDiffuseHash = null;
            if (orderedEntries.Count >= 2 && acc.RangeDiffuseHashes.Count >= 2)
            {
                var distinctHashes = orderedEntries
                    .Select(e => acc.RangeDiffuseHashes.TryGetValue((e.First, e.Count), out var dh) ? dh : null)
                    .Where(h => !string.IsNullOrEmpty(h))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();
                if (distinctHashes >= 1)
                {
                    groupByDiffuseHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var entry in orderedEntries)
                    {
                        if (acc.RangeDiffuseHashes.TryGetValue((entry.First, entry.Count), out var dh)
                            && !string.IsNullOrEmpty(dh))
                        {
                            groupByDiffuseHash.TryAdd(dh, entry.SubpartName);
                        }
                    }
                }
            }

            var ranges = orderedEntries
                .Select(e =>
                {
                    string? matGroup = null;
                    if (groupByDiffuseHash is not null
                        && acc.RangeDiffuseHashes.TryGetValue((e.First, e.Count), out var dh)
                        && groupByDiffuseHash.TryGetValue(dh, out var grpName))
                    {
                        matGroup = grpName;
                    }
                    return new PartDrawRange(e.SubpartName, e.First, e.Count, e.Instances, MaterialGroup: matGroup);
                })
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
                acc.IsFace,
                acc.Dx11IbHashes.Count > 0 ? acc.Dx11IbHashes : null,
                acc.Dx11VbHashes.Count > 0 ? acc.Dx11VbHashes : null,
                acc.Dx11TextureHashes.Count > 0 ? acc.Dx11TextureHashes : null,
                acc.ResolvedHasCensorOffset,
                acc.ResolvedSlotLayouts));
        }

        return extractedParts;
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
                // Union existing & incoming DX11 IB/VB/texture hashes while refreshing ranges & PreSkin!
                var mergedRanges = MergeRangesPreservingAnnotations(old.Ranges, incoming.Ranges);
                mergedParts[existingIdx] = old with
                {
                    PartId = string.IsNullOrWhiteSpace(incoming.PartId) ? old.PartId : incoming.PartId,
                    DisplayName = string.IsNullOrWhiteSpace(incoming.DisplayName) ? old.DisplayName : incoming.DisplayName,
                    Ranges = mergedRanges,
                    PreSkin = incoming.PreSkin ?? old.PreSkin,
                    KnownDx11Hashes = UnionHashLists(old.KnownDx11Hashes, incoming.KnownDx11Hashes),
                    KnownDx11VbHashes = UnionHashLists(old.KnownDx11VbHashes, incoming.KnownDx11VbHashes),
                    KnownDx11TextureHashes = UnionTextureHashMaps(old.KnownDx11TextureHashes, incoming.KnownDx11TextureHashes),
                    HasCensorSlotOffset = incoming.HasCensorSlotOffset ?? old.HasCensorSlotOffset,
                    Dx12SlotLayouts = incoming.Dx12SlotLayouts is { Count: > 0 } ? incoming.Dx12SlotLayouts : old.Dx12SlotLayouts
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

                // Even in replace mode, union newly probed DX11 mappings with previously curated ones if this IB already existed.
                var partToAdd = incoming with { PartId = uniqueId };
                if (replaceExistingParts && existingByIb.TryGetValue(incoming.Dx12IbHash, out var prev))
                {
                    partToAdd = partToAdd with
                    {
                        Ranges = MergeRangesPreservingAnnotations(prev.Ranges, incoming.Ranges),
                        KnownDx11Hashes = UnionHashLists(prev.KnownDx11Hashes, incoming.KnownDx11Hashes),
                        KnownDx11VbHashes = UnionHashLists(prev.KnownDx11VbHashes, incoming.KnownDx11VbHashes),
                        TextureSlotMap = incoming.TextureSlotMap ?? prev.TextureSlotMap,
                        KnownDx11TextureHashes = UnionTextureHashMaps(prev.KnownDx11TextureHashes, incoming.KnownDx11TextureHashes),
                        HasCensorSlotOffset = incoming.HasCensorSlotOffset ?? prev.HasCensorSlotOffset,
                        Dx12SlotLayouts = incoming.Dx12SlotLayouts is { Count: > 0 } ? incoming.Dx12SlotLayouts : prev.Dx12SlotLayouts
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

    private static HashSet<string> CollectSkinProbeIbHashes(string probeJson)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(probeJson);
            if (doc.RootElement.TryGetProperty("draws", out var draws) && draws.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in draws.EnumerateArray())
                {
                    if (d.TryGetProperty("ib", out var ib) && ib.ValueKind == JsonValueKind.Object)
                    {
                        var h = GetStr(ib, "hash");
                        if (!string.IsNullOrWhiteSpace(h) && h != "-") set.Add(h);
                    }
                }
            }
        }
        catch { }
        return set;
    }

    private static string? GetStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int GetInt(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.TryGetInt32(out var n) ? n : 0;

    private static int? GetNullableInt(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static void AppendHashArray(JsonElement parent, string prop, List<string> dest)
    {
        if (!parent.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var h = item.GetString()?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(h) || h.Length != 8 || !h.All(Uri.IsHexDigit)) continue;
            if (!dest.Contains(h, StringComparer.OrdinalIgnoreCase))
            {
                dest.Add(h);
            }
        }
    }

    private static IReadOnlyList<string>? UnionHashLists(IReadOnlyList<string>? first, IReadOnlyList<string>? second)
    {
        if (first is not { Count: > 0 } && second is not { Count: > 0 }) return null;
        var list = new List<string>();
        foreach (var h in (first ?? []).Concat(second ?? []))
        {
            var clean = h?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(clean)) continue;
            if (!list.Contains(clean, StringComparer.OrdinalIgnoreCase)) list.Add(clean);
        }
        return list.Count > 0 ? list : null;
    }

    private static Dictionary<string, List<string>>? UnionTextureHashMaps(
        Dictionary<string, List<string>>? first,
        Dictionary<string, List<string>>? second)
    {
        if (first is not { Count: > 0 } && second is not { Count: > 0 }) return null;
        var merged = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        void MergeOne(Dictionary<string, List<string>>? src)
        {
            if (src is null) return;
            foreach (var (slot, hashes) in src)
            {
                var normSlot = slot.Trim().ToLowerInvariant();
                if (!merged.TryGetValue(normSlot, out var list))
                {
                    list = [];
                    merged[normSlot] = list;
                }
                foreach (var h in hashes ?? [])
                {
                    var clean = h?.Trim().ToLowerInvariant();
                    if (string.IsNullOrEmpty(clean)) continue;
                    if (!list.Contains(clean, StringComparer.OrdinalIgnoreCase)) list.Add(clean);
                }
            }
        }
        MergeOne(first);
        MergeOne(second);
        return merged.Count > 0 ? merged : null;
    }

    private sealed record BindIaRow(string Role, int Slot, string Hash, int StartIndex, int IndexCount, string Ps, string ProducerCs, long ProducerCallIndex);
    private sealed record BindResRow(string Kind, int Reg, string Hash, int Stride, string Dim, int NumElements = 0, long ViewBytes = 0);
    private sealed record ProbePreSkinRow(
        int Id,
        string Cs,
        string T0Hash,
        string T1Hash,
        int PaletteSlot,
        int BlendStride,
        bool HasInferredGeometrySlots,
        string? PaletteProducerCs,
        int? BoneCount = null,
        int? OriginalVertexCount = null,
        IReadOnlyList<string>? Dx11VbHashes = null);

    private static IReadOnlyList<PartDrawRange> MergeRangesPreservingAnnotations(
        IReadOnlyList<PartDrawRange> oldRanges,
        IReadOnlyList<PartDrawRange> incomingRanges)
    {
        var primary = oldRanges.Count >= incomingRanges.Count ? oldRanges : incomingRanges;
        var secondary = ReferenceEquals(primary, oldRanges) ? incomingRanges : oldRanges;
        if (secondary.Count == 0) return primary;

        var secByKey = secondary
            .GroupBy(r => (r.FirstIndex, r.IndexCount))
            .ToDictionary(g => g.Key, g => g.First());

        return primary.Select(r =>
        {
            if (!secByKey.TryGetValue((r.FirstIndex, r.IndexCount), out var other)) return r;
            var notes = r.Notes ?? other.Notes;
            var matGroup = r.MaterialGroup ?? other.MaterialGroup;
            return notes == r.Notes && matGroup == r.MaterialGroup
                ? r
                : r with { Notes = notes, MaterialGroup = matGroup };
        }).ToList();
    }

    private static void TryObservePsSrvsLayout(IbAccumulator acc, JsonElement psSrvsEl)
    {
        var bySlot = new Dictionary<int, (int Format, int Width, int Height, int ArraySize)>();
        foreach (var item in psSrvsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var slot = GetInt(item, "slot");
            if (slot < 0) continue;
            var width = GetInt(item, "width");
            if (width <= 0) continue;
            var format = GetInt(item, "format");
            var height = GetInt(item, "height");
            var arraySize = item.TryGetProperty("array", out var arrProp) && arrProp.TryGetInt32(out var av) && av > 0 ? av : 1;
            bySlot[slot] = (format, width, height, arraySize);
        }

        if (!bySlot.TryGetValue(3, out var s3)
            || !bySlot.TryGetValue(4, out var s4)
            || !bySlot.TryGetValue(5, out var s5)
            || !bySlot.TryGetValue(6, out var s6))
        {
            return;
        }

        // Skip face LUT and outline passes — only classify verified 4-slot body/char color passes.
        if ((s4.Format == 10 && (s4.Height == 256 || s4.Height == 128))
            || s4.Format is 53 or 54 or 56
            || (s5.Format is 53 or 54 or 56 && s4.Format is not 28 and not 10))
        {
            return;
        }

        var hasCensor = false;
        if (s5.Format == 29 && s5.Height == 4)
        {
            hasCensor = true;
        }
        else if (s5.Format == 99
                 && bySlot.TryGetValue(7, out var s7)
                 && s7.Width >= 64
                 && s7.Width == s7.Height
                 && s7.ArraySize == 1
                 && s7.Format is 98 or 71 or 77 or 28)
        {
            hasCensor = true;
        }

        var layouts = new Dictionary<string, TextureSlotLayout>(StringComparer.OrdinalIgnoreCase)
        {
            ["ps-t3"] = new("Diffuse", s3.Format, s3.Width, s3.Height, s3.ArraySize),
            ["ps-t4"] = new("NormalMap", s4.Format, s4.Width, s4.Height, s4.ArraySize)
        };

        if (hasCensor)
        {
            layouts["ps-t5"] = new("Censor", s5.Format, s5.Width, s5.Height, s5.ArraySize);
            layouts["ps-t6"] = new("LightMap", s6.Format, s6.Width, s6.Height, s6.ArraySize);
            if (bySlot.TryGetValue(7, out var mat))
            {
                layouts["ps-t7"] = new("MaterialMap", mat.Format, mat.Width, mat.Height, mat.ArraySize);
            }
            for (var g = 8; g <= 15; g++)
            {
                if (bySlot.TryGetValue(g, out var gs)
                    && gs.Width >= 64 && gs.Width == gs.Height && gs.ArraySize == 1
                    && gs.Format is 99 or 72 or 71)
                {
                    layouts[$"ps-t{g}"] = new("GlowMap", gs.Format, gs.Width, gs.Height, gs.ArraySize);
                }
            }
        }
        else
        {
            layouts["ps-t5"] = new("LightMap", s5.Format, s5.Width, s5.Height, s5.ArraySize);
            layouts["ps-t6"] = new("MaterialMap", s6.Format, s6.Width, s6.Height, s6.ArraySize);
            for (var g = 7; g <= 14; g++)
            {
                if (bySlot.TryGetValue(g, out var gs)
                    && gs.Width >= 64 && gs.Width == gs.Height && gs.ArraySize == 1
                    && gs.Format is 99 or 72 or 71)
                {
                    layouts[$"ps-t{g}"] = new("GlowMap", gs.Format, gs.Width, gs.Height, gs.ArraySize);
                }
            }
        }

        acc.ObserveCensorOffset(hasCensor, layouts);
    }

    private sealed class IbAccumulator(string ibHash)
    {
        public string IbHash { get; } = ibHash;
        public Dictionary<(int First, int Count), int> Ranges { get; } = [];
        public Dictionary<(int First, int Count), string> RangeDiffuseHashes { get; } = [];
        public PreSkinSignature? PreSkin { get; set; }
        public string MainPs { get; set; } = string.Empty;
        public HashSet<string> ObservedPsHashes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? DiffuseDdsPath { get; set; }
        public bool IsFace { get; set; }
        public List<string> Dx11IbHashes { get; } = [];
        public List<string> Dx11VbHashes { get; } = [];
        public Dictionary<string, List<string>> Dx11TextureHashes { get; } = new(StringComparer.OrdinalIgnoreCase);
        private bool? _observedHasCensorOffset;
        private bool _hasConflictingCensorOffset;
        private Dictionary<string, TextureSlotLayout>? _slotLayouts;
        public bool? ResolvedHasCensorOffset => _hasConflictingCensorOffset ? null : _observedHasCensorOffset;
        public Dictionary<string, TextureSlotLayout>? ResolvedSlotLayouts => _hasConflictingCensorOffset ? null : _slotLayouts;

        public void ObserveCensorOffset(bool hasCensor, Dictionary<string, TextureSlotLayout> layouts)
        {
            if (_hasConflictingCensorOffset) return;
            if (_observedHasCensorOffset is null)
            {
                _observedHasCensorOffset = hasCensor;
                _slotLayouts = layouts;
            }
            else if (_observedHasCensorOffset.Value != hasCensor)
            {
                _hasConflictingCensorOffset = true;
                _observedHasCensorOffset = null;
                _slotLayouts = null;
            }
        }

        public void AddDx11VbHash(string? hash)
        {
            var clean = hash?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(clean) || clean.Length != 8 || !clean.All(Uri.IsHexDigit)) return;
            if (!Dx11VbHashes.Contains(clean, StringComparer.OrdinalIgnoreCase)) Dx11VbHashes.Add(clean);
        }

        public void AddDx11TextureHash(string slot, string? hash)
        {
            var clean = hash?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(clean) || clean.Length != 8 || !clean.All(Uri.IsHexDigit)) return;
            var normSlot = slot.Trim().ToLowerInvariant();
            if (!Dx11TextureHashes.TryGetValue(normSlot, out var list))
            {
                list = [];
                Dx11TextureHashes[normSlot] = list;
            }
            if (!list.Contains(clean, StringComparer.OrdinalIgnoreCase)) list.Add(clean);
        }
    }
}
