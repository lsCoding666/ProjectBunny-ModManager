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

StructuredBuffer<Vertex40> InputVertices : register(t0);
RWBuffer<float> OutputFloats : register(u0);

[numthreads(64, 1, 1)]
void main(uint3 thread : SV_DispatchThreadID) {
    uint count = 0, stride = 0;
    InputVertices.GetDimensions(count, stride);
    uint i = thread.x;
    if (i >= count) return;

    Vertex40 v = InputVertices[i];
    uint baseIdx = i * 10u;
    OutputFloats[baseIdx + 0u] = asfloat(v.d0);
    OutputFloats[baseIdx + 1u] = asfloat(v.d1);
    OutputFloats[baseIdx + 2u] = asfloat(v.d2);
    OutputFloats[baseIdx + 3u] = asfloat(v.d3);
    OutputFloats[baseIdx + 4u] = asfloat(v.d4);
    OutputFloats[baseIdx + 5u] = asfloat(v.d5);
    OutputFloats[baseIdx + 6u] = asfloat(v.d6);
    OutputFloats[baseIdx + 7u] = asfloat(v.d7);
    OutputFloats[baseIdx + 8u] = asfloat(v.d8);
    OutputFloats[baseIdx + 9u] = asfloat(v.d9);
}
