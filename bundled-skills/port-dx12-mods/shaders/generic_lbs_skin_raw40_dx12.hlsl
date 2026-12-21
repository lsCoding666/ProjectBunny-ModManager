struct Bone {
    float4 c0;
    float4 c1;
    float4 c2;
    float4 c3;
};
struct Vertex {
    float3 position;
    float3 normal;
    float4 tangent;
};
struct Influence {
    float4 weight;
    uint4 index;
};
ByteAddressBuffer SourceVertices : register(t0);
StructuredBuffer<Influence> Influences : register(t1);
StructuredBuffer<Bone> Palette : register(t2);
RWStructuredBuffer<Vertex> Output : register(u0);

[numthreads(64, 1, 1)]
void main(uint3 thread : SV_DispatchThreadID) {
    uint byteCount = 0;
    SourceVertices.GetDimensions(byteCount);
    uint infCount = 0, infStride = 0;
    Influences.GetDimensions(infCount, infStride);
    uint count = min(byteCount / 40u, infCount);
    uint i = thread.x;
    if (i >= count) return;

    uint baseOffset = i * 40u;
    Vertex source;
    source.position = asfloat(SourceVertices.Load3(baseOffset));
    source.normal = asfloat(SourceVertices.Load3(baseOffset + 12u));
    source.tangent = asfloat(SourceVertices.Load4(baseOffset + 24u));

    uint paletteCount = 0, paletteStride = 0;
    Palette.GetDimensions(paletteCount, paletteStride);

    Influence skin = Influences[i];
    float3x3 skinTransform = 0;
    float3 translation = 0;
    [unroll]
    for (uint j = 0; j < 4; ++j) {
        uint boneIdx = skin.index[j];
        if (boneIdx >= paletteCount) boneIdx = 0;
        Bone bone = Palette[boneIdx];
        float3x3 rows = transpose(float3x3(bone.c0.xyz, bone.c1.xyz, bone.c2.xyz));
        skinTransform += skin.weight[j] * rows;
        translation += skin.weight[j] * bone.c3.xyz;
    }
    Vertex result;
    result.position = mul(skinTransform, source.position) + translation;
    result.normal = mul(skinTransform, source.normal);
    result.tangent = float4(mul(skinTransform, source.tangent.xyz), source.tangent.w);
    Output[i] = result;
}
