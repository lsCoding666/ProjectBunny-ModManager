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

Buffer<uint> InputWords : register(t0);
RWStructuredBuffer<Vertex40> OutputVertices : register(u0);

[numthreads(64, 1, 1)]
void main(uint3 thread : SV_DispatchThreadID) {
    uint wordCount = 0;
    InputWords.GetDimensions(wordCount);
    uint outCount = 0, outStride = 0;
    OutputVertices.GetDimensions(outCount, outStride);
    uint count = min(wordCount / 10u, outCount);
    uint i = thread.x;
    if (i >= count) return;

    uint baseIdx = i * 10u;
    Vertex40 v;
    v.d0 = InputWords[baseIdx + 0u];
    v.d1 = InputWords[baseIdx + 1u];
    v.d2 = InputWords[baseIdx + 2u];
    v.d3 = InputWords[baseIdx + 3u];
    v.d4 = InputWords[baseIdx + 4u];
    v.d5 = InputWords[baseIdx + 5u];
    v.d6 = InputWords[baseIdx + 6u];
    v.d7 = InputWords[baseIdx + 7u];
    v.d8 = InputWords[baseIdx + 8u];
    v.d9 = InputWords[baseIdx + 9u];
    OutputVertices[i] = v;
}
