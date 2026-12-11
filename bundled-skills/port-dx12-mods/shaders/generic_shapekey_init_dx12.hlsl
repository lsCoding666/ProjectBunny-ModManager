struct Vertex {
    float3 position;
    float3 normal;
    float4 tangent;
};

StructuredBuffer<Vertex> BaseVertices : register(t0);
RWStructuredBuffer<Vertex> WorkVertices : register(u0);

[numthreads(64, 1, 1)]
void main(uint3 thread : SV_DispatchThreadID) {
    uint count, stride;
    BaseVertices.GetDimensions(count, stride);
    uint i = thread.x;
    if (i >= count) return;
    WorkVertices[i] = BaseVertices[i];
}
