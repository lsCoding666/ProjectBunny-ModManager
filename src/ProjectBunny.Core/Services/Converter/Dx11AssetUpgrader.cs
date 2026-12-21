using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services.Converter;

internal static class Dx11AssetUpgrader
{
    public static byte[] UpgradeLegacyFaceTexcoord36To48(byte[] src36)
    {
        var vertexCount = src36.Length / 36;
        var dst48 = new byte[vertexCount * 48];
        for (var i = 0; i < vertexCount; i++)
        {
            var srcOff = i * 36;
            var dstOff = i * 48;
            // ZZZ 2.5+/3.x widened Face stream-1 COLOR0 from R8G8B8A8_UNORM (4 bytes) to R32G32B32A32_FLOAT (16 bytes),
            // shifting TEXCOORD0..3 (32 bytes) from offset 4..35 to offset 16..47.
            for (var c = 0; c < 4; c++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(dst48.AsSpan(dstOff + c * 4, 4), src36[srcOff + c] / 255.0f);
            }
            // In legacy 36-byte Face buffers byte[3] is 0 on all vertices, whereas ZZZ 3.x 48-byte FaceB/FaceC
            // (where TEXCOORD3 != (0.5, 0.5)) expects COLOR0.a = 1.0f.
            if (src36[srcOff + 3] == 0)
            {
                var uv3X = BinaryPrimitives.ReadSingleLittleEndian(src36.AsSpan(srcOff + 28, 4));
                var uv3Y = BinaryPrimitives.ReadSingleLittleEndian(src36.AsSpan(srcOff + 32, 4));
                if (MathF.Abs(uv3X - 0.5f) > 0.01f || MathF.Abs(uv3Y - 0.5f) > 0.01f)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(dst48.AsSpan(dstOff + 12, 4), 1.0f);
                }
            }
            Buffer.BlockCopy(src36, srcOff + 4, dst48, dstOff + 16, 32);
        }
        return dst48;
    }

    public static (int MaxBoneIndex, int DistinctBoneCount) InspectBlendBoneRange(byte[] bytes, int blendStride)
    {
        var maxBone = -1;
        var bones = new HashSet<uint>();
        if (blendStride == 4)
        {
            var count = bytes.Length / 4;
            for (var i = 0; i < count; i++)
            {
                var b = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4, 4));
                bones.Add(b);
                if (b <= int.MaxValue && (int)b > maxBone) maxBone = (int)b;
            }
            return (maxBone, bones.Count);
        }

        if (blendStride is 8 or 16)
        {
            var weightCount = blendStride / 8;
            var idxOffset = weightCount * 4;
            var vertsCompact = bytes.Length / blendStride;
            for (var i = 0; i < vertsCompact; i++)
            {
                var off = i * blendStride;
                for (var j = 0; j < weightCount; j++)
                {
                    var w = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off + j * 4, 4));
                    if (w > 0f)
                    {
                        var bi = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(off + idxOffset + j * 4, 4));
                        bones.Add(bi);
                        if (bi <= int.MaxValue && (int)bi > maxBone) maxBone = (int)bi;
                    }
                }
            }
            return (maxBone, bones.Count);
        }

        var stride = Math.Max(32, blendStride);
        var verts = bytes.Length / stride;
        for (var i = 0; i < verts; i++)
        {
            var off = i * stride;
            for (var j = 0; j < 4; j++)
            {
                var w = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off + j * 4, 4));
                if (w > 0f)
                {
                    var bi = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(off + 16 + j * 4, 4));
                    bones.Add(bi);
                    if (bi <= int.MaxValue && (int)bi > maxBone) maxBone = (int)bi;
                }
            }
        }
        return (maxBone, bones.Count);
    }

    /// <summary>
    /// Upgrades compact 8-byte (1 weight + 1 bone index) or 16-byte (2 weights + 2 bone indices) Blend buffers
    /// into standard 32-byte (float4 weights + uint4 bone indices) layout for generic_lbs_skin_dx12.cso.
    /// </summary>
    public static byte[] UpgradeCompactBlendTo32(byte[] src, int blendStride, int? liveBoneCount = null)
    {
        if (blendStride is not (8 or 16))
        {
            return src;
        }

        var weightCount = blendStride / 8;
        var halfBytes = weightCount * 4;
        var vertexCount = src.Length / blendStride;
        var dst = new byte[vertexCount * 32];
        for (var i = 0; i < vertexCount; i++)
        {
            var srcOff = i * blendStride;
            var dstOff = i * 32;
            if (blendStride == 8 && liveBoneCount == 1)
            {
                // 1-bone rigid accessory (e.g. ZZZ ShoulderAmmo with live blendStride=4, boneCount=1) whose DX11
                // exporter wrote 8-byte [0.0f, 1] or [0, 0]: force rigid weight 1.0 on bone 0 so vertices never
                // collapse to origin or read out-of-bounds bone 1.
                BinaryPrimitives.WriteSingleLittleEndian(dst.AsSpan(dstOff, 4), 1.0f);
                BinaryPrimitives.WriteUInt32LittleEndian(dst.AsSpan(dstOff + 16, 4), 0u);
                continue;
            }

            Buffer.BlockCopy(src, srcOff, dst, dstOff, halfBytes);
            Buffer.BlockCopy(src, srcOff + halfBytes, dst, dstOff + 16, halfBytes);

            if (blendStride == 8)
            {
                var w0 = BinaryPrimitives.ReadSingleLittleEndian(dst.AsSpan(dstOff, 4));
                if (w0 <= 1e-6f || float.IsNaN(w0) || float.IsInfinity(w0))
                {
                    BinaryPrimitives.WriteSingleLittleEndian(dst.AsSpan(dstOff, 4), 1.0f);
                }

                var b0 = BinaryPrimitives.ReadUInt32LittleEndian(dst.AsSpan(dstOff + 16, 4));
                if (liveBoneCount is int mb && mb > 0 && b0 >= (uint)mb)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.AsSpan(dstOff + 16, 4), 0u);
                }
            }
        }

        if (blendStride == 16 && liveBoneCount is int mb16 && mb16 > 0)
        {
            var (sanitized, _) = SanitizeBlend32OutOfBounds(dst, mb16);
            dst = sanitized;
        }

        return dst;
    }

    public static (int TotalVertices, int AnyOobVertices, int DominantOobVertices, int PureOobVertices)
        InspectBlendOutOfBoundsStats(byte[] bytes, int blendStride, int liveBoneCount)
    {
        if (blendStride < 32 || liveBoneCount <= 0)
        {
            return (0, 0, 0, 0);
        }

        var verts = bytes.Length / blendStride;
        int anyOob = 0, domOob = 0, pureOob = 0;
        for (var i = 0; i < verts; i++)
        {
            var off = i * blendStride;
            float wIn = 0f, wOut = 0f;
            for (var j = 0; j < 4; j++)
            {
                var w = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off + j * 4, 4));
                if (w <= 1e-6f || float.IsNaN(w) || float.IsInfinity(w)) continue;
                var b = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(off + 16 + j * 4, 4));
                if (b >= (uint)liveBoneCount) wOut += w;
                else wIn += w;
            }
            if (wOut > 1e-6f)
            {
                anyOob++;
                if (wOut >= 0.5f && wOut > wIn) domOob++;
                if (wOut > 0.05f && wIn < 0.05f) pureOob++;
            }
        }
        return (verts, anyOob, domOob, pureOob);
    }

    /// <summary>
    /// Clears dirty out-of-bounds bone slots (bone >= liveBoneCount) in 32-byte Blend buffers when the vertex
    /// already has valid in-bounds bone weights (e.g., ZhuYuanBodyBlend.buf where valid weights already sum to ~1.0
    /// alongside stray bone 119/120 weights). Re-normalizes remaining valid weights if their sum is below 0.99.
    /// </summary>
    public static (byte[] Bytes, int SanitizedVertices) SanitizeBlend32OutOfBounds(byte[] src, int liveBoneCount)
    {
        if (liveBoneCount <= 0 || src.Length < 32)
        {
            return (src, 0);
        }

        var verts = src.Length / 32;
        byte[]? dst = null;
        var sanitized = 0;

        Span<float> w = stackalloc float[4];
        Span<uint> b = stackalloc uint[4];

        for (var i = 0; i < verts; i++)
        {
            var off = i * 32;
            var hasOob = false;
            var wIn = 0f;
            for (var j = 0; j < 4; j++)
            {
                w[j] = BinaryPrimitives.ReadSingleLittleEndian(src.AsSpan(off + j * 4, 4));
                b[j] = BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(off + 16 + j * 4, 4));
                if (w[j] > 1e-6f && !float.IsNaN(w[j]) && !float.IsInfinity(w[j]))
                {
                    if (b[j] >= (uint)liveBoneCount) hasOob = true;
                    else wIn += w[j];
                }
            }

            if (!hasOob || wIn <= 0.05f) continue;

            dst ??= (byte[])src.Clone();
            sanitized++;
            var scale = wIn < 0.99f ? 1.0f / wIn : 1.0f;
            for (var j = 0; j < 4; j++)
            {
                if (b[j] >= (uint)liveBoneCount)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(dst.AsSpan(off + j * 4, 4), 0f);
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.AsSpan(off + 16 + j * 4, 4), 0u);
                }
                else if (scale != 1.0f && w[j] > 1e-6f)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(dst.AsSpan(off + j * 4, 4), w[j] * scale);
                }
            }
        }

        return (dst ?? src, sanitized);
    }

    public static (byte[] OutBytes, string OutFormat, Dictionary<(int Count, int Start, int Base), (int Count, int Start, int Base)>? Remap)
        ConvertIndexBuffer(byte[] rawBytes, string srcFormat, List<(int Count, int Start, int Base)> draws)
    {
        var indices = ReadIndices(rawBytes, srcFormat);
        var hasNonZeroBase = draws.Any(d => d.Base != 0);

        if (!hasNonZeroBase || draws.Count == 0)
        {
            var maxIdx = indices.Length > 0 ? indices.Max() : 0u;
            var outFmt = maxIdx > 65535 ? "r32_uint" : "r16_uint";
            return (WriteIndices(indices, outFmt), outFmt, null);
        }

        var packed = new List<uint>();
        var remap = new Dictionary<(int, int, int), (int, int, int)>();
        foreach (var (count, start, baseV) in draws)
        {
            if (count <= 0) continue;
            var key = (count, start, baseV);
            if (remap.ContainsKey(key)) continue;
            var newStart = packed.Count;
            for (var i = 0; i < count && start + i < indices.Length; i++)
            {
                packed.Add((uint)(indices[start + i] + baseV));
            }
            remap[key] = (count, newStart, 0);
        }

        var arr = packed.ToArray();
        var packedMax = arr.Length > 0 ? arr.Max() : 0u;
        var packedFmt = packedMax > 65535 ? "r32_uint" : "r16_uint";
        return (WriteIndices(arr, packedFmt), packedFmt, remap);
    }

    public static uint[] ReadIndices(byte[] bytes, string format)
    {
        if (format.Contains("r16", StringComparison.OrdinalIgnoreCase))
        {
            var count = bytes.Length / 2;
            var arr = new uint[count];
            for (var i = 0; i < count; i++)
            {
                arr[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i * 2, 2));
            }
            return arr;
        }
        else
        {
            var count = bytes.Length / 4;
            var arr = new uint[count];
            for (var i = 0; i < count; i++)
            {
                arr[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4, 4));
            }
            return arr;
        }
    }

    public static byte[] WriteIndices(uint[] indices, string format)
    {
        if (format.Contains("r16", StringComparison.OrdinalIgnoreCase))
        {
            var bytes = new byte[indices.Length * 2];
            for (var i = 0; i < indices.Length; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2, 2), (ushort)indices[i]);
            }
            return bytes;
        }
        else
        {
            var bytes = new byte[indices.Length * 4];
            for (var i = 0; i < indices.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4, 4), indices[i]);
            }
            return bytes;
        }
    }

    public static byte[] PadOrTrimBuffer(byte[] src, int targetBytes)
    {
        if (src.Length == targetBytes) return src;
        var dst = new byte[targetBytes];
        Buffer.BlockCopy(src, 0, dst, 0, Math.Min(src.Length, targetBytes));
        return dst;
    }

    public static CrossPartSo0MergePlan? TryBuildCrossPartSo0MergedDraw(
        ModSourceVfs vfs,
        IbDrawInfo draw,
        CharacterPartProfile consumerPart,
        PartDrawRange range,
        int drawIdx,
        EmittedPreSkinInfo consumerPreSkin,
        Dictionary<string, (string PreSkinKey, string PartId)> so0ProducerKeyByAlias,
        Dictionary<string, EmittedPreSkinInfo> emittedPreSkins,
        Dictionary<string, (string IniPath, string BaseDir, string OrigName, Dictionary<string, string> Kv)> allResources,
        string meshesDir,
        HashSet<string> neededShaders,
        StringBuilder sb)
    {
        if (consumerPreSkin.PosStride != 40
            || string.IsNullOrEmpty(consumerPreSkin.PrimaryTexcoordVfs)
            || string.IsNullOrEmpty(consumerPreSkin.PrimaryBlendVfs))
        {
            return null;
        }

        // Discover borrowed producer aliases referenced via `vb0 = <alias>` in draw.Body.
        var consumerKey = consumerPart.PreSkin!.T0PositionHash.ToLowerInvariant();
        var borrowedAliases = new List<(string Alias, EmittedPreSkinInfo Producer)>();
        var seenAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match vm in Regex.Matches(draw.Body, @"^[ \t]*vb0[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            var alias = vm.Groups[1].Value.Trim();
            if (!seenAliases.Add(alias)) continue;
            if (!so0ProducerKeyByAlias.TryGetValue(alias, out var prodRef)) continue;
            if (prodRef.PreSkinKey.Equals(consumerKey, StringComparison.OrdinalIgnoreCase)) continue;
            if (!emittedPreSkins.TryGetValue(prodRef.PreSkinKey, out var prodInfo)) continue;
            if (prodInfo.PosStride != 40
                || prodInfo.PrimaryTexcoordStride != consumerPreSkin.PrimaryTexcoordStride
                || prodInfo.BlendStride != consumerPreSkin.BlendStride
                || string.IsNullOrEmpty(prodInfo.PrimaryTexcoordVfs)
                || string.IsNullOrEmpty(prodInfo.PrimaryBlendVfs))
            {
                return null;
            }
            borrowedAliases.Add((alias, prodInfo));
        }

        if (borrowedAliases.Count == 0) return null;

        // Pass 1: load referenced IBs and collect all drawindexed calls + unique borrowed vertex indices per producer.
        var loadedIbs = new Dictionary<string, uint[]>(StringComparer.OrdinalIgnoreCase);
        uint[]? LoadIb(string resName)
        {
            if (loadedIbs.TryGetValue(resName, out var cached)) return cached;
            if (!allResources.TryGetValue(resName, out var ibInfo) || !ibInfo.Kv.TryGetValue("filename", out var ibRaw))
            {
                return null;
            }
            var ibVfs = vfs.ResolvePath(ibInfo.BaseDir, ibRaw);
            if (ibVfs is null) return null;
            var srcFmt = (ibInfo.Kv.TryGetValue("format", out var fmt) ? fmt : "dxgi_format_r32_uint")
                .ToLowerInvariant()
                .Replace("dxgi_format_", string.Empty);
            var arr = ReadIndices(vfs.ReadBytes(ibVfs), srcFmt);
            loadedIbs[resName] = arr;
            return arr;
        }

        var borrowedSet = borrowedAliases.ToDictionary(x => x.Alias, x => x.Producer, StringComparer.OrdinalIgnoreCase);
        var usedVertsByAlias = borrowedAliases.ToDictionary(x => x.Alias, _ => new HashSet<uint>(), StringComparer.OrdinalIgnoreCase);
        var drawOps = new List<(int LineIdx, uint[] SrcIndices, string? Alias, int Count, int Start, int BaseV)>();

        var currentIb = draw.IndexResource;
        string? currentAlias = null;
        var lines = draw.Body.Split(['\r', '\n']);

        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var rawLine = lines[lineIdx];
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;

            var ibM = Regex.Match(trimmed, @"^ib[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (ibM.Success)
            {
                currentIb = ibM.Groups[1].Value.Trim();
                continue;
            }

            var vb0M = Regex.Match(trimmed, @"^vb0[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (vb0M.Success)
            {
                var target = vb0M.Groups[1].Value.Trim();
                currentAlias = borrowedSet.ContainsKey(target) ? target : null;
                continue;
            }

            var dm = Dx11IniSyntax.DrawIndexedRegex.Match(rawLine);
            if (!dm.Success) continue;
            if (string.IsNullOrEmpty(currentIb)) return null;
            var srcIndices = LoadIb(currentIb);
            if (srcIndices is null) return null;

            var count = int.Parse(dm.Groups[1].Value);
            var start = int.Parse(dm.Groups[2].Value);
            var baseV = int.Parse(dm.Groups[3].Value);
            drawOps.Add((lineIdx, srcIndices, currentAlias, count, start, baseV));

            if (currentAlias is not null)
            {
                var prodVerts = borrowedSet[currentAlias].VertexCount;
                var usedSet = usedVertsByAlias[currentAlias];
                for (var i = 0; i < count && start + i < srcIndices.Length; i++)
                {
                    var v = (long)srcIndices[start + i] + baseV;
                    if (v >= 0 && v < prodVerts)
                    {
                        usedSet.Add((uint)v);
                    }
                }
            }
        }

        if (drawOps.Count == 0) return null;

        // Decide per borrowed producer whether to compact via indexed gather (keeps mega-meshes like 107k-vert Body
        // well under the 4 MB command_list transient pool and often inside R16_UINT!).
        var uncompactedTotalBytes = ((long)consumerPreSkin.VertexCount + borrowedAliases.Sum(b => (long)b.Producer.VertexCount)) * 40L;
        var aliasPlans = new List<(string Alias, EmittedPreSkinInfo Producer, int BaseOffset, int EffectiveCount, uint[]? GatherIndices, Dictionary<uint, int>? OrigToCompact)>();
        var aliasPlanByName = new Dictionary<string, (int BaseOffset, Dictionary<uint, int>? OrigToCompact)>(StringComparer.OrdinalIgnoreCase);
        var totalVertices = consumerPreSkin.VertexCount;

        foreach (var (alias, prod) in borrowedAliases)
        {
            var uniqueVerts = usedVertsByAlias[alias].OrderBy(v => v).ToArray();
            if (uniqueVerts.Length == 0) continue;

            var shouldCompact = uniqueVerts.Length < prod.VertexCount
                && (uncompactedTotalBytes > 4L * 1024 * 1024 || (prod.VertexCount - uniqueVerts.Length) >= 1024);

            if (shouldCompact)
            {
                var map = new Dictionary<uint, int>(uniqueVerts.Length);
                for (var i = 0; i < uniqueVerts.Length; i++) map[uniqueVerts[i]] = i;
                aliasPlans.Add((alias, prod, totalVertices, uniqueVerts.Length, uniqueVerts, map));
                aliasPlanByName[alias] = (totalVertices, map);
                totalVertices += uniqueVerts.Length;
            }
            else
            {
                aliasPlans.Add((alias, prod, totalVertices, prod.VertexCount, null, null));
                aliasPlanByName[alias] = (totalVertices, null);
                totalVertices += prod.VertexCount;
            }
        }

        if (aliasPlans.Count == 0) return null;

        // Pass 2: pack all drawindexed calls into a single unified index buffer.
        var mergedIndices = new List<uint>();
        var lineDrawRemap = new Dictionary<int, (int Count, int Start, int Base)>();
        foreach (var op in drawOps)
        {
            var newStart = mergedIndices.Count;
            if (op.Alias is not null && aliasPlanByName.TryGetValue(op.Alias, out var aPlan))
            {
                for (var i = 0; i < op.Count && op.Start + i < op.SrcIndices.Length; i++)
                {
                    var rawV = (uint)((long)op.SrcIndices[op.Start + i] + op.BaseV);
                    var mappedV = aPlan.OrigToCompact is not null && aPlan.OrigToCompact.TryGetValue(rawV, out var compactIdx)
                        ? (uint)(aPlan.BaseOffset + compactIdx)
                        : (uint)(aPlan.BaseOffset + rawV);
                    mergedIndices.Add(mappedV);
                }
            }
            else
            {
                for (var i = 0; i < op.Count && op.Start + i < op.SrcIndices.Length; i++)
                {
                    mergedIndices.Add((uint)((long)op.SrcIndices[op.Start + i] + op.BaseV));
                }
            }
            lineDrawRemap[op.LineIdx] = (op.Count, newStart, 0);
        }

        if (mergedIndices.Count == 0) return null;

        // Concatenate Texcoord and Blend buffers in exact vertex-offset order (gathering compacted rows when enabled).
        var tcStride = consumerPreSkin.PrimaryTexcoordStride;
        var blStride = consumerPreSkin.BlendStride;
        using var mergedTcMs = new MemoryStream(totalVertices * tcStride);
        using var mergedBlMs = new MemoryStream(totalVertices * blStride);

        var consumerTc = PadOrTrimBuffer(vfs.ReadBytes(consumerPreSkin.PrimaryTexcoordVfs!), consumerPreSkin.VertexCount * tcStride);
        var consumerBl = PadOrTrimBuffer(vfs.ReadBytes(consumerPreSkin.PrimaryBlendVfs!), consumerPreSkin.VertexCount * blStride);
        mergedTcMs.Write(consumerTc);
        mergedBlMs.Write(consumerBl);

        foreach (var (_, prod, _, _, gatherIndices, _) in aliasPlans)
        {
            var prodTc = PadOrTrimBuffer(vfs.ReadBytes(prod.PrimaryTexcoordVfs!), prod.VertexCount * tcStride);
            var prodBl = PadOrTrimBuffer(vfs.ReadBytes(prod.PrimaryBlendVfs!), prod.VertexCount * blStride);
            if (gatherIndices is not null)
            {
                foreach (var v in gatherIndices)
                {
                    var vi = (int)v;
                    mergedTcMs.Write(prodTc, vi * tcStride, tcStride);
                    mergedBlMs.Write(prodBl, vi * blStride, blStride);
                }
            }
            else
            {
                mergedTcMs.Write(prodTc);
                mergedBlMs.Write(prodBl);
            }
        }

        var mergedTcFile = $"{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_MergedTexcoord.buf";
        var mergedBlFile = $"{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_MergedBlend.buf";
        File.WriteAllBytes(Path.Combine(meshesDir, mergedTcFile), mergedTcMs.ToArray());
        File.WriteAllBytes(Path.Combine(meshesDir, mergedBlFile), mergedBlMs.ToArray());

        var mergedTcRes = $"Resource_{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_MergedTexcoord";
        var mergedBlRes = $"Resource_{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_MergedBlend";

        sb.AppendLine($"[{mergedTcRes}]");
        sb.AppendLine("type = Buffer");
        sb.AppendLine($"stride = {tcStride}");
        sb.AppendLine($"filename = PortMeshes\\{mergedTcFile}");
        sb.AppendLine();

        sb.AppendLine($"[{mergedBlRes}]");
        sb.AppendLine("type = Buffer");
        sb.AppendLine($"stride = {blStride}");
        sb.AppendLine($"filename = PortMeshes\\{mergedBlFile}");
        sb.AppendLine();

        var mergedIdxArr = mergedIndices.ToArray();
        var maxIdx = mergedIdxArr.Max();
        var outFmt = maxIdx > 65535 ? "r32_uint" : "r16_uint";
        var mergedIbFile = $"{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_Merged.ib";
        File.WriteAllBytes(Path.Combine(meshesDir, mergedIbFile), WriteIndices(mergedIdxArr, outFmt));
        var mergedIbRes = $"Resource_{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_MergedIndex";

        sb.AppendLine($"[{mergedIbRes}]");
        sb.AppendLine("type = Buffer");
        sb.AppendLine($"format = DXGI_FORMAT_{outFmt.ToUpperInvariant()}");
        sb.AppendLine($"filename = PortMeshes\\{mergedIbFile}");
        sb.AppendLine();

        // Emit runtime vertex concat CS chain (`generic_concat_vb40_dx12.cso` or compacted `generic_concat_gather_vb40_dx12.cso`)
        // so cross-part draws read both consumer and producer freshly skinned vertices on the exact same frame with zero lag!
        var mergeShaders = new List<string>();
        var curSrcRes = consumerPreSkin.SkinnedOutRes;
        var curCount = consumerPreSkin.VertexCount;
        var finalOutRes = string.Empty;

        for (var bi = 0; bi < aliasPlans.Count; bi++)
        {
            var (_, prod, _, effCount, gatherIndices, _) = aliasPlans[bi];
            curCount += effCount;
            var stepSuffix = aliasPlans.Count == 1 ? string.Empty : $"_{bi + 1}";
            var outRes = $"Resource_{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_MergedOut{stepSuffix}";
            var csName = $"CustomShader_{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_Merge_{prod.PartId}{stepSuffix}";

            string? gatherRes = null;
            if (gatherIndices is not null)
            {
                var gatherBytes = new byte[gatherIndices.Length * 4];
                for (var gi = 0; gi < gatherIndices.Length; gi++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(gatherBytes.AsSpan(gi * 4, 4), gatherIndices[gi]);
                }
                var gatherFile = $"{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_Gather_{prod.PartId}{stepSuffix}.buf";
                File.WriteAllBytes(Path.Combine(meshesDir, gatherFile), gatherBytes);
                gatherRes = $"Resource_{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_Gather_{prod.PartId}{stepSuffix}";
                sb.AppendLine($"[{gatherRes}]");
                sb.AppendLine("type = StructuredBuffer");
                sb.AppendLine("stride = 4");
                sb.AppendLine($"filename = PortMeshes\\{gatherFile}");
                sb.AppendLine();
            }

            // Always declare compute_scope = command_list + compute_full_write = 1 so PublishComputeWrites publishes
            // the freshly merged UAV to `vb0 = <outRes>` on the same draw command list!
            sb.AppendLine($"[{outRes}]");
            sb.AppendLine("type = RWStructuredBuffer");
            sb.AppendLine("stride = 40");
            sb.AppendLine($"array = {curCount}");
            sb.AppendLine("compute_scope = command_list");
            sb.AppendLine("compute_full_write = 1");
            sb.AppendLine();

            var gX = (curCount + 63) / 64;
            var shaderFile = gatherRes is not null ? "generic_concat_gather_vb40_dx12.cso" : "generic_concat_vb40_dx12.cso";
            neededShaders.Add(shaderFile);
            sb.AppendLine($"[{csName}]");
            sb.AppendLine($"cs = shaders\\{shaderFile}");
            sb.AppendLine($"cs-t0 = {curSrcRes}");
            sb.AppendLine($"cs-t1 = {prod.SkinnedOutRes}");
            if (gatherRes is not null)
            {
                sb.AppendLine($"cs-t2 = {gatherRes}");
            }
            sb.AppendLine($"cs-u0 = {outRes}");
            sb.AppendLine($"dispatch = {gX}, 1, 1");
            sb.AppendLine();

            mergeShaders.Add(csName);
            curSrcRes = outRes;
            finalOutRes = outRes;
        }

        return new CrossPartSo0MergePlan(mergeShaders, finalOutRes, mergedTcRes, mergedBlRes, mergedIbRes, lineDrawRemap);
    }

    public sealed record SequentialMultiIbMergePlan(
        string MergedIndexResName,
        string MergedFormat,
        int TotalIndexCount,
        Dictionary<int, (int Count, int Start, int Base)> LineDrawRemap);

    /// <summary>
    /// Merges multiple index buffers switched sequentially (or across non-diverging conditional branches)
    /// inside a single TextureOverride draw section into one concatenated index buffer, and rewrites every
    /// drawindexed line to its offset in the merged buffer.
    /// Necessary because Project Bunny DX12 stores a single indexBuffer per TextureOverride replacement:
    /// switching `ib = ...` multiple times in one section overwrites the IB for all earlier draws.
    /// </summary>
    public static SequentialMultiIbMergePlan? TryBuildSequentialMultiIbMerge(
        ModSourceVfs vfs,
        string drawBody,
        string partId,
        string subpartName,
        int drawIdx,
        IReadOnlyList<string> distinctIbResources,
        Dictionary<string, (string IniPath, string BaseDir, string OrigName, Dictionary<string, string> Kv)> allResources,
        Dictionary<string, string> callableBodies,
        string meshesDir,
        StringBuilder sb)
    {
        if (distinctIbResources.Count < 2 || string.IsNullOrWhiteSpace(drawBody))
            return null;

        // Bail if any called CommandList inside this draw section transitively binds `ib =` or emits `drawindexed`,
        // since we only remap drawindexed lines inside drawBody itself.
        var lines = drawBody.Split(['\r', '\n']);
        foreach (var rawLine in lines)
        {
            var runMatch = Regex.Match(rawLine.Trim(), @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.IgnoreCase);
            if (!runMatch.Success) continue;
            var target = runMatch.Groups[1].Value.Trim();
            if (!callableBodies.TryGetValue(target, out var calledBody)) continue;
            if (Regex.IsMatch(calledBody, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                || Dx11IniSyntax.HasTransitiveDrawCall(calledBody, callableBodies))
            {
                return null;
            }
        }

        // Load all sub-IBs and concatenate into a single uint[] buffer.
        var merged = new List<uint>();
        var subIbOffsets = new Dictionary<string, (int Offset, int Count)>(StringComparer.OrdinalIgnoreCase);
        uint maxIndex = 0;

        foreach (var srcIbRes in distinctIbResources)
        {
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
            var indices = ReadIndices(vfs.ReadBytes(ibVfs), srcFmt);
            var offset = merged.Count;
            merged.AddRange(indices);
            for (var k = 0; k < indices.Length; k++)
            {
                if (indices[k] > maxIndex) maxIndex = indices[k];
            }
            subIbOffsets[srcIbRes] = (offset, indices.Length);
        }

        if (subIbOffsets.Count < 2 || merged.Count == 0)
            return null;

        // Walk drawBody with a branch stack so we can statically map every drawindexed line to its active sub-IB.
        // If a drawindexed appears after an if/else that diverged on `ib =`, bail and keep the legacy conditional multi-IB path.
        var lineDrawRemap = new Dictionary<int, (int Count, int Start, int Base)>();
        var usedSubIbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var branchStack = new Stack<(string? OuterIb, bool Modified)>();
        string? currentIb = null;

        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var trimmed = lines[lineIdx].Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;

            if (Regex.IsMatch(trimmed, @"^if\b", RegexOptions.IgnoreCase))
            {
                branchStack.Push((currentIb, false));
                continue;
            }
            if (Regex.IsMatch(trimmed, @"^(?:elif|else\s+if|else)\b", RegexOptions.IgnoreCase))
            {
                if (branchStack.Count > 0)
                {
                    currentIb = branchStack.Peek().OuterIb;
                }
                continue;
            }
            if (Regex.IsMatch(trimmed, @"^endif\b", RegexOptions.IgnoreCase))
            {
                if (branchStack.Count > 0)
                {
                    var frame = branchStack.Pop();
                    currentIb = frame.Modified ? null : frame.OuterIb;
                    if (frame.Modified && branchStack.Count > 0)
                    {
                        var parent = branchStack.Pop();
                        branchStack.Push((parent.OuterIb, true));
                    }
                }
                continue;
            }

            var ibMatch = Regex.Match(trimmed, @"^ib[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (ibMatch.Success)
            {
                var res = ibMatch.Groups[1].Value.Trim();
                currentIb = res.Equals("null", StringComparison.OrdinalIgnoreCase) ? null : res;
                if (branchStack.Count > 0)
                {
                    var top = branchStack.Pop();
                    branchStack.Push((top.OuterIb, true));
                }
                continue;
            }

            var dm = Dx11IniSyntax.DrawIndexedRegex.Match(trimmed);
            if (dm.Success)
            {
                if (currentIb is null || !subIbOffsets.TryGetValue(currentIb, out var sub))
                    return null;
                var count = int.Parse(dm.Groups[1].Value);
                var start = int.Parse(dm.Groups[2].Value);
                var baseV = int.Parse(dm.Groups[3].Value);
                lineDrawRemap[lineIdx] = (count, start + sub.Offset, baseV);
                usedSubIbs.Add(currentIb);
                continue;
            }

            if (Regex.IsMatch(trimmed, @"^drawindexed[ \t]*=[ \t]*auto\b", RegexOptions.IgnoreCase))
            {
                if (currentIb is null || !subIbOffsets.TryGetValue(currentIb, out var sub))
                    return null;
                lineDrawRemap[lineIdx] = (sub.Count, sub.Offset, 0);
                usedSubIbs.Add(currentIb);
            }
        }

        if (lineDrawRemap.Count < 2 || usedSubIbs.Count < 2)
            return null;

        var outFmt = maxIndex > 65535 ? "r32_uint" : "r16_uint";
        var outBytes = WriteIndices(merged.ToArray(), outFmt);
        var ibFileName = $"{partId}_{subpartName}_{drawIdx}.ib";
        File.WriteAllBytes(Path.Combine(meshesDir, ibFileName), outBytes);
        var ibOutResName = $"Resource_{partId}_{subpartName}_{drawIdx}_Index";

        sb.AppendLine($"[{ibOutResName}]");
        sb.AppendLine("type = Buffer");
        sb.AppendLine($"format = DXGI_FORMAT_{outFmt.ToUpperInvariant()}");
        sb.AppendLine($"filename = PortMeshes\\{ibFileName}");
        sb.AppendLine();

        return new SequentialMultiIbMergePlan(ibOutResName, outFmt, merged.Count, lineDrawRemap);
    }
}
