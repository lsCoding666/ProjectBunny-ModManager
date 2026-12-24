Buffer<uint> InputWords : register(t0);
RWBuffer<uint> OutputWords : register(u0);

[numthreads(256, 1, 1)]
void main(uint3 thread : SV_DispatchThreadID) {
    uint inCount = 0;
    InputWords.GetDimensions(inCount);
    uint outCount = 0;
    OutputWords.GetDimensions(outCount);
    uint count = min(inCount, outCount);
    uint i = thread.x;
    if (i >= count) return;
    OutputWords[i] = InputWords[i];
}
