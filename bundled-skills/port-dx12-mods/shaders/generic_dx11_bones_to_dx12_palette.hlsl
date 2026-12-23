struct Bone {
    float4 c0;
    float4 c1;
    float4 c2;
    float4 c3;
};

Buffer<float4> Dx11Bones : register(t0);
RWStructuredBuffer<Bone> Dx12Palette : register(u0);

[numthreads(64, 1, 1)]
void main(uint3 thread : SV_DispatchThreadID) {
    uint inFloat4Count = 0;
    Dx11Bones.GetDimensions(inFloat4Count);
    uint outCount = 0, outStride = 0;
    Dx12Palette.GetDimensions(outCount, outStride);
    uint maxBones = min(inFloat4Count / 3u, outCount);
    uint b = thread.x;
    if (b >= maxBones) return;

    uint baseIdx = b * 3u;
    float4 r0 = Dx11Bones[baseIdx + 0u];
    float4 r1 = Dx11Bones[baseIdx + 1u];
    float4 r2 = Dx11Bones[baseIdx + 2u];

    Bone m;
    m.c0 = float4(r0.x, r1.x, r2.x, 0.0f);
    m.c1 = float4(r0.y, r1.y, r2.y, 0.0f);
    m.c2 = float4(r0.z, r1.z, r2.z, 0.0f);
    m.c3 = float4(r0.w, r1.w, r2.w, 1.0f);
    Dx12Palette[b] = m;
}
