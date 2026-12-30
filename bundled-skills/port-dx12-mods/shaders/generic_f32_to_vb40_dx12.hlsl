struct Vertex40 {
    uint d0;
    uint d1;
    uint d2;
    uint d3;
    uint d4;
    uint d5;
    uint d6;
    uint d7;
    uint d8;
    uint d9;
};

Buffer<float> InputFloats : register(t0);
RWStructuredBuffer<Vertex40> OutputVertices : register(u0);

[numthreads(64, 1, 1)]
void main(uint3 thread : SV_DispatchThreadID) {
    uint floatCount = 0;
    InputFloats.GetDimensions(floatCount);
    uint outCount = 0, outStride = 0;
    OutputVertices.GetDimensions(outCount, outStride);
    uint count = min(floatCount / 10u, outCount);
    uint i = thread.x;
    if (i >= count) return;

    uint baseIdx = i * 10u;
    Vertex40 v;
    v.d0 = asuint(InputFloats[baseIdx + 0u]);
    v.d1 = asuint(InputFloats[baseIdx + 1u]);
    v.d2 = asuint(InputFloats[baseIdx + 2u]);
    v.d3 = asuint(InputFloats[baseIdx + 3u]);
    v.d4 = asuint(InputFloats[baseIdx + 4u]);
    v.d5 = asuint(InputFloats[baseIdx + 5u]);
    v.d6 = asuint(InputFloats[baseIdx + 6u]);
    v.d7 = asuint(InputFloats[baseIdx + 7u]);
    v.d8 = asuint(InputFloats[baseIdx + 8u]);
    v.d9 = asuint(InputFloats[baseIdx + 9u]);
    OutputVertices[i] = v;
}
