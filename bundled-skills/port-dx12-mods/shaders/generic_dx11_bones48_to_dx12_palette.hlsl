struct Bone64 {
    float4 c0;
    float4 c1;
    float4 c2;
    float4 c3;
};

struct Bone48 {
    float4 r0;
    float4 r1;
    float4 r2;
};

StructuredBuffer<Bone48> Dx11Bones : register(t0);
RWStructuredBuffer<Bone64> Dx12Palette : register(u0);

[numthreads(64, 1, 1)]
void main(uint3 thread : SV_DispatchThreadID) {
    uint inCount = 0, inStride = 0;
    Dx11Bones.GetDimensions(inCount, inStride);
    uint outCount = 0, outStride = 0;
    Dx12Palette.GetDimensions(outCount, outStride);
    uint maxBones = min(inCount, outCount);
    uint b = thread.x;
    if (b >= maxBones) return;

    Bone48 src = Dx11Bones[b];
    Bone64 m;
    m.c0 = float4(src.r0.x, src.r1.x, src.r2.x, 0.0f);
    m.c1 = float4(src.r0.y, src.r1.y, src.r2.y, 0.0f);
    m.c2 = float4(src.r0.z, src.r1.z, src.r2.z, 0.0f);
    m.c3 = float4(src.r0.w, src.r1.w, src.r2.w, 1.0f);
    Dx12Palette[b] = m;
}
