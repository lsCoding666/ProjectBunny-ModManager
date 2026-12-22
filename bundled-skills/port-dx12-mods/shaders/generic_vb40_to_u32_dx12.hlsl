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
RWBuffer<uint> OutputWords : register(u0);

[numthreads(64, 1, 1)]
void main(uint3 thread : SV_DispatchThreadID) {
    uint count = 0, stride = 0;
    InputVertices.GetDimensions(count, stride);
    uint i = thread.x;
    if (i >= count) return;

    Vertex40 v = InputVertices[i];
    uint baseIdx = i * 10u;
    OutputWords[baseIdx + 0u] = v.d0;
    OutputWords[baseIdx + 1u] = v.d1;
    OutputWords[baseIdx + 2u] = v.d2;
    OutputWords[baseIdx + 3u] = v.d3;
    OutputWords[baseIdx + 4u] = v.d4;
    OutputWords[baseIdx + 5u] = v.d5;
    OutputWords[baseIdx + 6u] = v.d6;
    OutputWords[baseIdx + 7u] = v.d7;
    OutputWords[baseIdx + 8u] = v.d8;
    OutputWords[baseIdx + 9u] = v.d9;
}
