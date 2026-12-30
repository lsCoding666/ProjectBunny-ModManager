struct Bone64 {
    float4 c0;
    float4 c1;
    float4 c2;
    float4 c3;
};

struct Joint {
    row_major float3x3 r;
    float3 t;
};

struct Affine {
    float4 r0;
    float4 r1;
    float4 r2;
};

StructuredBuffer<Joint> Donor0 : register(t0);
StructuredBuffer<Joint> Donor1 : register(t1);
StructuredBuffer<Joint> Donor2 : register(t2);
StructuredBuffer<Joint> Donor3 : register(t3);
StructuredBuffer<Joint> Donor4 : register(t4);
StructuredBuffer<Joint> Donor5 : register(t5);
StructuredBuffer<Joint> Donor6 : register(t6);
StructuredBuffer<Joint> Donor7 : register(t7);
// Two uint4 entries per ZZMS component:
//   [2k + 0] = (vg_offset, vg_count, parent_index, 1)
//   [2k + 1] = (anchor_slot_in_parent, anchor_slot_in_self, 0, 0)
Buffer<uint4> Components : register(t8);
Texture1D<float4> IniParams : register(t120);

RWStructuredBuffer<Bone64> OutPalette : register(u0);

groupshared uint gOffsets[8];
groupshared uint gCounts[8];
groupshared uint gChosenSlot[8];
groupshared uint gDonorCount;
groupshared uint gTotalSlots;
groupshared uint gTargetComp;
groupshared uint gCompCount;
groupshared Affine gToSelf[16];

Joint ReadDonor(uint k, uint idx) {
    if (k == 0u) return Donor0[idx];
    if (k == 1u) return Donor1[idx];
    if (k == 2u) return Donor2[idx];
    if (k == 3u) return Donor3[idx];
    if (k == 4u) return Donor4[idx];
    if (k == 5u) return Donor5[idx];
    if (k == 6u) return Donor6[idx];
    return Donor7[idx];
}

uint GetDonorLen(uint k) {
    uint len = 0u, st = 0u;
    if (k == 0u) { Donor0.GetDimensions(len, st); return len; }
    if (k == 1u) { Donor1.GetDimensions(len, st); return len; }
    if (k == 2u) { Donor2.GetDimensions(len, st); return len; }
    if (k == 3u) { Donor3.GetDimensions(len, st); return len; }
    if (k == 4u) { Donor4.GetDimensions(len, st); return len; }
    if (k == 5u) { Donor5.GetDimensions(len, st); return len; }
    if (k == 6u) { Donor6.GetDimensions(len, st); return len; }
    Donor7.GetDimensions(len, st);
    return len;
}

Affine IdentityAffine() {
    Affine m;
    m.r0 = float4(1.0f, 0.0f, 0.0f, 0.0f);
    m.r1 = float4(0.0f, 1.0f, 0.0f, 0.0f);
    m.r2 = float4(0.0f, 0.0f, 1.0f, 0.0f);
    return m;
}

Affine JointToAffine(Joint j) {
    Affine m;
    m.r0 = float4(j.r[0][0], j.r[0][1], j.r[0][2], j.t.x);
    m.r1 = float4(j.r[1][0], j.r[1][1], j.r[1][2], j.t.y);
    m.r2 = float4(j.r[2][0], j.r[2][1], j.r[2][2], j.t.z);
    return m;
}

Bone64 AffineToBone64(Affine m) {
    Bone64 b;
    b.c0 = float4(m.r0.x, m.r1.x, m.r2.x, 0.0f);
    b.c1 = float4(m.r0.y, m.r1.y, m.r2.y, 0.0f);
    b.c2 = float4(m.r0.z, m.r1.z, m.r2.z, 0.0f);
    b.c3 = float4(m.r0.w, m.r1.w, m.r2.w, 1.0f);
    return b;
}

float4 MulRow(float4 row, Affine b) {
    return row.x * b.r0 + row.y * b.r1 + row.z * b.r2 + float4(0.0f, 0.0f, 0.0f, row.w);
}

Affine MulAffine(Affine a, Affine b) {
    Affine m;
    m.r0 = MulRow(a.r0, b);
    m.r1 = MulRow(a.r1, b);
    m.r2 = MulRow(a.r2, b);
    return m;
}

Affine InverseAffine(Affine m) {
    float3 a = m.r0.xyz;
    float3 b = m.r1.xyz;
    float3 c = m.r2.xyz;
    float3 c0 = cross(b, c);
    float3 c1 = cross(c, a);
    float3 c2 = cross(a, b);
    float det = dot(a, c0);
    Affine r = IdentityAffine();
    if (abs(det) >= 1e-20f) {
        float invDet = 1.0f / det;
        float3 i0 = float3(c0.x, c1.x, c2.x) * invDet;
        float3 i1 = float3(c0.y, c1.y, c2.y) * invDet;
        float3 i2 = float3(c0.z, c1.z, c2.z) * invDet;
        float3 t = float3(m.r0.w, m.r1.w, m.r2.w);
        r.r0 = float4(i0, -dot(i0, t));
        r.r1 = float4(i1, -dot(i1, t));
        r.r2 = float4(i2, -dot(i2, t));
    }
    return r;
}

Affine ReadPoolSlot(uint slot, uint donorCount) {
    [loop]
    for (uint k = 0u; k < donorCount; ++k) {
        uint off = gOffsets[k];
        uint cnt = gCounts[k];
        if (slot >= off && slot < off + cnt) {
            uint localIdx = slot - off;
            uint srcIdx = gChosenSlot[k] * cnt + localIdx;
            if (srcIdx < GetDonorLen(k)) {
                return JointToAffine(ReadDonor(k, srcIdx));
            }
            break;
        }
    }
    return IdentityAffine();
}

Affine ToRoot(uint k, uint donorCount) {
    Affine acc = IdentityAffine();
    [loop]
    for (uint step = 0u; step < 16u; ++step) {
        uint4 entry = Components[k * 2u + 0u];
        if (entry.z == k) {
            break;
        }
        uint4 anchor = Components[k * 2u + 1u];
        Affine edge = MulAffine(ReadPoolSlot(anchor.x, donorCount), InverseAffine(ReadPoolSlot(anchor.y, donorCount)));
        acc = MulAffine(edge, acc);
        k = entry.z;
    }
    return acc;
}

[numthreads(256, 1, 1)]
void main(uint3 tid : SV_DispatchThreadID) {
    if (tid.x == 0u) {
        uint dCount = min(8u, (uint)max(0.0f, IniParams[87].x + 0.5f));
        uint tSlots = (uint)max(0.0f, IniParams[87].y + 0.5f);
        uint targetComp = (uint)max(0.0f, IniParams[87].z + 0.5f);
        uint compCount = min(16u, (uint)max(0.0f, IniParams[87].w + 0.5f));

        uint outLen = 0u, outSt = 0u;
        OutPalette.GetDimensions(outLen, outSt);
        tSlots = min(tSlots, outLen);

        uint latestSeq[8];
        bool inited[8];
        [unroll]
        for (uint k = 0u; k < 8u; ++k) {
            if (k < dCount) {
                uint off = (uint)max(0.0f, IniParams[88u + k].x + 0.5f);
                uint cnt = (uint)max(0.0f, IniParams[88u + k].y + 0.5f);
                gOffsets[k] = off;
                gCounts[k] = cnt;
                uint dLen = GetDonorLen(k);
                uint hIdx = 8u * cnt + 8u;
                if (cnt > 0u && hIdx < dLen) {
                    Joint hMeta = ReadDonor(k, hIdx);
                    bool ok = (hMeta.t.z != 0.0f);
                    inited[k] = ok;
                    latestSeq[k] = ok ? asuint(hMeta.t.x) : 0u;
                } else {
                    inited[k] = false;
                    latestSeq[k] = 0u;
                }
            } else {
                gOffsets[k] = 0u;
                gCounts[k] = 0u;
                inited[k] = false;
                latestSeq[k] = 0u;
            }
        }

        uint masterSeq = (dCount > 0u && inited[0]) ? latestSeq[0] : 0u;
        uint matchedSeq = 0u;
        if (masterSeq > 0u) {
            [loop]
            for (uint back = 0u; back < 7u; ++back) {
                if (back >= masterSeq) break;
                uint cand = masterSeq - back;
                uint candSlot = cand & 7u;
                bool allMatch = true;
                [loop]
                for (uint d = 0u; d < dCount; ++d) {
                    uint cntD = gCounts[d];
                    uint dLenD = GetDonorLen(d);
                    uint tagIdx = 8u * cntD + candSlot;
                    if (!inited[d] || cntD == 0u || tagIdx >= dLenD) {
                        allMatch = false;
                        break;
                    }
                    Joint tagMeta = ReadDonor(d, tagIdx);
                    if (tagMeta.t.z == 0.0f || asuint(tagMeta.t.x) != cand) {
                        allMatch = false;
                        break;
                    }
                }
                if (allMatch) {
                    matchedSeq = cand;
                    break;
                }
            }
        }

        [unroll]
        for (uint m = 0u; m < 8u; ++m) {
            if (matchedSeq > 0u) {
                gChosenSlot[m] = matchedSeq & 7u;
            } else if (m < dCount && inited[m] && latestSeq[m] > 0u) {
                gChosenSlot[m] = latestSeq[m] & 7u;
            } else {
                gChosenSlot[m] = 0u;
            }
        }

        Affine invTargetToRoot = IdentityAffine();
        if (compCount > 0u && targetComp < compCount) {
            invTargetToRoot = InverseAffine(ToRoot(targetComp, dCount));
        }
        [loop]
        for (uint c = 0u; c < compCount; ++c) {
            if (c == targetComp) {
                gToSelf[c] = IdentityAffine();
            } else {
                gToSelf[c] = MulAffine(invTargetToRoot, ToRoot(c, dCount));
            }
        }

        gDonorCount = dCount;
        gTotalSlots = tSlots;
        gTargetComp = targetComp;
        gCompCount = compCount;
    }

    GroupMemoryBarrierWithGroupSync();

    uint totalSlots = gTotalSlots;
    uint donorCount = gDonorCount;
    uint compCount = gCompCount;
    uint targetComp = gTargetComp;

    [loop]
    for (uint slot = tid.x; slot < totalSlots; slot += 256u) {
        Affine bone = ReadPoolSlot(slot, donorCount);
        if (compCount > 0u) {
            uint owner = compCount;
            [loop]
            for (uint c = 0u; c < compCount; ++c) {
                uint4 entry = Components[c * 2u + 0u];
                if (slot >= entry.x && slot < entry.x + entry.y) {
                    owner = c;
                    break;
                }
            }
            if (owner < compCount && owner != targetComp) {
                bone = MulAffine(gToSelf[owner], bone);
            }
        }
        OutPalette[slot] = AffineToBone64(bone);
    }
}
