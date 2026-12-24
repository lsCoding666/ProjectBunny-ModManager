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

StructuredBuffer<Bone64> Dx12Palette : register(t0);
RWStructuredBuffer<Bone48> Dx11OrigBones : register(u0);
RWStructuredBuffer<Bone48> Dx11OutBones : register(u1);

[numthreads(64, 1, 1)]
void main(uint3 thread : SV_DispatchThreadID) {
    uint maxBones = 0, outStride = 0;
    Dx11OrigBones.GetDimensions(maxBones, outStride);
    uint b = thread.x;
    if (b >= maxBones) return;

    uint palCount = 0, palStride = 0;
    Dx12Palette.GetDimensions(palCount, palStride);

    Bone48 outMat;
    outMat.r0 = float4(1.0f, 0.0f, 0.0f, 0.0f);
    outMat.r1 = float4(0.0f, 1.0f, 0.0f, 0.0f);
    outMat.r2 = float4(0.0f, 0.0f, 1.0f, 0.0f);
    if (b < palCount) {
        Bone64 m = Dx12Palette[b];
        outMat.r0 = float4(m.c0.x, m.c1.x, m.c2.x, m.c3.x);
        outMat.r1 = float4(m.c0.y, m.c1.y, m.c2.y, m.c3.y);
        outMat.r2 = float4(m.c0.z, m.c1.z, m.c2.z, m.c3.z);
    }

    Dx11OrigBones[b] = outMat;
    Dx11OutBones[b] = outMat;
}
