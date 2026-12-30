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

StructuredBuffer<Bone64> Dx12Palette : register(t0);
StructuredBuffer<Joint> MasterRing : register(t1);
Texture1D<float4> IniParams : register(t120);
RWStructuredBuffer<Joint> DonorRing : register(u0);

groupshared uint gTargetSeq;
groupshared uint gFirstInit;

[numthreads(256, 1, 1)]
void main(uint3 tid : SV_DispatchThreadID) {
    uint count = (uint)max(0.0f, IniParams[88].y + 0.5f);
    bool isMaster = (IniParams[88].z > 0.5f);
    uint masterCount = (uint)max(0.0f, IniParams[88].w + 0.5f);

    uint ringLen = 0u, ringStride = 0u;
    DonorRing.GetDimensions(ringLen, ringStride);
    uint headerIdx = 8u * count + 8u;
    bool validCfg = (count > 0u && headerIdx < ringLen);

    if (tid.x == 0u && validCfg) {
        Joint meta = DonorRing[headerIdx];
        bool uninit = (meta.t.z == 0.0f);
        uint lastSeq = uninit ? 0u : asuint(meta.t.x);
        uint mySeq = 1u;

        if (isMaster) {
            mySeq = lastSeq + 1u;
        } else {
            uint mLen = 0u, mSt = 0u;
            MasterRing.GetDimensions(mLen, mSt);
            uint mHeaderIdx = 8u * masterCount + 8u;
            uint mSeq = 0u;
            if (masterCount > 0u && mHeaderIdx < mLen) {
                Joint mMeta = MasterRing[mHeaderIdx];
                if (mMeta.t.z != 0.0f) {
                    mSeq = asuint(mMeta.t.x);
                }
            }
            if (mSeq == 0u) {
                mySeq = 1u;
            } else if (mSeq > lastSeq) {
                mySeq = mSeq;
            } else {
                mySeq = mSeq + 1u;
            }
        }

        if (mySeq == 0u) {
            mySeq = 1u;
        }
        gTargetSeq = mySeq;
        gFirstInit = uninit ? 1u : 0u;
    }

    GroupMemoryBarrierWithGroupSync();

    if (validCfg) {
        uint palCount = 0u, palStride = 0u;
        Dx12Palette.GetDimensions(palCount, palStride);
        uint targetSeq = gTargetSeq;
        uint slot = targetSeq & 7u;
        uint baseIdx = slot * count;
        bool firstInit = (gFirstInit != 0u);

        [loop]
        for (uint b = tid.x; b < count; b += 256u) {
            Joint cur;
            cur.r = float3x3(
                1.0f, 0.0f, 0.0f,
                0.0f, 1.0f, 0.0f,
                0.0f, 0.0f, 1.0f);
            cur.t = float3(0.0f, 0.0f, 0.0f);
            if (b < palCount) {
                Bone64 m = Dx12Palette[b];
                cur.r = float3x3(
                    m.c0.x, m.c1.x, m.c2.x,
                    m.c0.y, m.c1.y, m.c2.y,
                    m.c0.z, m.c1.z, m.c2.z);
                cur.t = float3(m.c3.x, m.c3.y, m.c3.z);
            }

            DonorRing[baseIdx + b] = cur;
            if (firstInit && slot != 0u) {
                DonorRing[b] = cur;
            }
        }
    }

    AllMemoryBarrierWithGroupSync();

    if (validCfg && tid.x == 0u) {
        uint targetSeq = gTargetSeq;
        uint slot = targetSeq & 7u;
        Joint tagEntry;
        tagEntry.r = float3x3(
            0.0f, 0.0f, 0.0f,
            0.0f, 0.0f, 0.0f,
            0.0f, 0.0f, 0.0f);
        tagEntry.t = float3(asfloat(targetSeq), 0.0f, 1.0f);
        DonorRing[8u * count + slot] = tagEntry;
        if (gFirstInit != 0u && slot != 0u) {
            DonorRing[8u * count] = tagEntry;
        }
        DonorRing[headerIdx] = tagEntry;
    }
}
