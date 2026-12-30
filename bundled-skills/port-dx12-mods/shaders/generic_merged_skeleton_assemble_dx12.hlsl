struct Joint {
    row_major float3x3 r;
    float3 t;
};

struct MergedJointEntry {
    Joint current;
    Joint previous;
};

StructuredBuffer<Joint> Donor0 : register(t0);
StructuredBuffer<Joint> Donor1 : register(t1);
StructuredBuffer<Joint> Donor2 : register(t2);
StructuredBuffer<Joint> Donor3 : register(t3);
StructuredBuffer<Joint> Donor4 : register(t4);
StructuredBuffer<Joint> Donor5 : register(t5);
StructuredBuffer<Joint> Donor6 : register(t6);
StructuredBuffer<Joint> Donor7 : register(t7);
Texture1D<float4> IniParams : register(t120);

RWStructuredBuffer<MergedJointEntry> MergedStore : register(u0);
RWStructuredBuffer<Joint> PrevStore : register(u1);

groupshared uint gOffsets[8];
groupshared uint gCounts[8];
groupshared uint gChosenSlot[8];
groupshared uint gDonorCount;
groupshared uint gTotalSlots;
groupshared uint gChosenSeq;
groupshared uint gPrevUninit;
groupshared uint gSeqAdvanced;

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

Joint MakeIdentityJoint() {
    Joint j;
    j.r = float3x3(
        1.0f, 0.0f, 0.0f,
        0.0f, 1.0f, 0.0f,
        0.0f, 0.0f, 1.0f);
    j.t = float3(0.0f, 0.0f, 0.0f);
    return j;
}

[numthreads(256, 1, 1)]
void main(uint3 tid : SV_DispatchThreadID) {
    if (tid.x == 0u) {
        uint dCount = min(8u, (uint)max(0.0f, IniParams[87].x + 0.5f));
        uint tSlots = (uint)max(0.0f, IniParams[87].y + 0.5f);
        uint storeLen = 0u, storeSt = 0u;
        MergedStore.GetDimensions(storeLen, storeSt);
        tSlots = min(tSlots, storeLen);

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

        uint chosenSeq = matchedSeq > 0u ? matchedSeq : masterSeq;
        uint prevLen = 0u, prevSt = 0u;
        PrevStore.GetDimensions(prevLen, prevSt);
        uint prevMetaIdx = 2u * tSlots;
        bool pUninit = true;
        bool sAdv = false;
        if (tSlots > 0u && prevMetaIdx < prevLen) {
            Joint pMeta = PrevStore[prevMetaIdx];
            pUninit = (pMeta.t.z == 0.0f);
            uint lastChosen = pUninit ? 0u : asuint(pMeta.t.x);
            sAdv = (!pUninit && chosenSeq > 0u && chosenSeq != lastChosen);
        }

        gDonorCount = dCount;
        gTotalSlots = tSlots;
        gChosenSeq = chosenSeq;
        gPrevUninit = pUninit ? 1u : 0u;
        gSeqAdvanced = sAdv ? 1u : 0u;
    }

    GroupMemoryBarrierWithGroupSync();

    uint totalSlots = gTotalSlots;
    uint donorCount = gDonorCount;
    uint prevLen2 = 0u, prevSt2 = 0u;
    PrevStore.GetDimensions(prevLen2, prevSt2);
    bool hasPrevRing = (totalSlots > 0u && (2u * totalSlots) < prevLen2);

    [loop]
    for (uint dstIdx = tid.x; dstIdx < totalSlots; dstIdx += 256u) {
        Joint cur = MakeIdentityJoint();
        [loop]
        for (uint k = 0u; k < donorCount; ++k) {
            uint off = gOffsets[k];
            uint cnt = gCounts[k];
            if (dstIdx >= off && dstIdx < off + cnt) {
                uint localIdx = dstIdx - off;
                uint readIdx = gChosenSlot[k] * cnt + localIdx;
                if (readIdx < GetDonorLen(k)) {
                    cur = ReadDonor(k, readIdx);
                }
                break;
            }
        }

        Joint prev = cur;
        if (hasPrevRing) {
            if (gPrevUninit != 0u) {
                PrevStore[totalSlots + dstIdx] = cur;
                PrevStore[dstIdx] = cur;
                prev = cur;
            } else if (gSeqAdvanced != 0u) {
                Joint lastCur = PrevStore[dstIdx];
                PrevStore[totalSlots + dstIdx] = lastCur;
                PrevStore[dstIdx] = cur;
                prev = lastCur;
            } else {
                prev = PrevStore[totalSlots + dstIdx];
                PrevStore[dstIdx] = cur;
            }
        }

        MergedJointEntry entry;
        entry.current = cur;
        entry.previous = prev;
        MergedStore[dstIdx] = entry;
    }

    AllMemoryBarrierWithGroupSync();

    if (hasPrevRing && tid.x == 0u) {
        Joint newPMeta;
        newPMeta.r = float3x3(
            0.0f, 0.0f, 0.0f,
            0.0f, 0.0f, 0.0f,
            0.0f, 0.0f, 0.0f);
        newPMeta.t = float3(asfloat(gChosenSeq), 0.0f, 1.0f);
        PrevStore[2u * totalSlots] = newPMeta;
    }
}
