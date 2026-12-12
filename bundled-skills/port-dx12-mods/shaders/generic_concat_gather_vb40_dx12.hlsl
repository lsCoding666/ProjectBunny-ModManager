struct Vertex {
    float3 position;
    float3 normal;
    float4 tangent;
};

StructuredBuffer<Vertex> FirstVertices : register(t0);
StructuredBuffer<Vertex> SecondVertices : register(t1);
StructuredBuffer<uint> GatherIndices : register(t2);
RWStructuredBuffer<Vertex> MergedVertices : register(u0);

[numthreads(64, 1, 1)]
void main(uint3 thread : SV_DispatchThreadID) {
    uint firstCount, gatherCount, stride;
    FirstVertices.GetDimensions(firstCount, stride);
    GatherIndices.GetDimensions(gatherCount, stride);
    uint i = thread.x;
    if (i < firstCount) {
        MergedVertices[i] = FirstVertices[i];
    } else if (i < firstCount + gatherCount) {
        MergedVertices[i] = SecondVertices[GatherIndices[i - firstCount]];
    }
}
