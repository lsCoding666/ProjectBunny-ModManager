struct Blend32 {
    uint d0;
    uint d1;
    uint d2;
    uint d3;
    uint d4;
    uint d5;
    uint d6;
    uint d7;
};

Buffer<uint> InputWords : register(t0);
RWStructuredBuffer<Blend32> OutputInfluences : register(u0);

[numthreads(64, 1, 1)]
void main(uint3 thread : SV_DispatchThreadID) {
    uint wordCount = 0;
    InputWords.GetDimensions(wordCount);
    uint outCount = 0, outStride = 0;
    OutputInfluences.GetDimensions(outCount, outStride);
    uint count = min(wordCount / 8u, outCount);
    uint i = thread.x;
    if (i >= count) return;

    uint baseIdx = i * 8u;
    Blend32 b;
    b.d0 = InputWords[baseIdx + 0u];
    b.d1 = InputWords[baseIdx + 1u];
    b.d2 = InputWords[baseIdx + 2u];
    b.d3 = InputWords[baseIdx + 3u];
    b.d4 = InputWords[baseIdx + 4u];
    b.d5 = InputWords[baseIdx + 5u];
    b.d6 = InputWords[baseIdx + 6u];
    b.d7 = InputWords[baseIdx + 7u];
    OutputInfluences[i] = b;
}
