struct Bone {
    float4 c0;
    float4 c1;
    float4 c2;
    float4 c3;
};

StructuredBuffer<Bone> Dx12Palette : register(t0);
RWBuffer<float4> Dx11OrigBones : register(u0);
RWBuffer<float4> Dx11OutBones : register(u1);

[numthreads(64, 1, 1)]
void main(uint3 thread : SV_DispatchThreadID) {
    uint outFloat4Count = 0;
    Dx11OrigBones.GetDimensions(outFloat4Count);
    uint maxBones = outFloat4Count / 3u;
    uint b = thread.x;
    if (b >= maxBones) return;

    uint palCount = 0, palStride = 0;
    Dx12Palette.GetDimensions(palCount, palStride);

    float4 r0 = float4(1.0f, 0.0f, 0.0f, 0.0f);
    float4 r1 = float4(0.0f, 1.0f, 0.0f, 0.0f);
    float4 r2 = float4(0.0f, 0.0f, 1.0f, 0.0f);
    if (b < palCount) {
        Bone m = Dx12Palette[b];
        r0 = float4(m.c0.x, m.c1.x, m.c2.x, m.c3.x);
        r1 = float4(m.c0.y, m.c1.y, m.c2.y, m.c3.y);
        r2 = float4(m.c0.z, m.c1.z, m.c2.z, m.c3.z);
    }

    uint baseIdx = b * 3u;
    Dx11OrigBones[baseIdx + 0u] = r0;
    Dx11OrigBones[baseIdx + 1u] = r1;
    Dx11OrigBones[baseIdx + 2u] = r2;
    Dx11OutBones[baseIdx + 0u] = r0;
    Dx11OutBones[baseIdx + 1u] = r1;
    Dx11OutBones[baseIdx + 2u] = r2;
}
