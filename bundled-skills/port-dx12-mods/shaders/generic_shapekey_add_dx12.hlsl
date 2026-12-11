struct Vertex {
    float3 position;
    float3 normal;
    float4 tangent;
};

StructuredBuffer<Vertex> BaseVertices : register(t0);
StructuredBuffer<Vertex> ShapeKeyVertices : register(t1);
Buffer<float4> IniParams : register(t120);
RWStructuredBuffer<Vertex> WorkVertices : register(u0);

[numthreads(64, 1, 1)]
void main(uint3 thread : SV_DispatchThreadID) {
    uint count, stride;
    BaseVertices.GetDimensions(count, stride);
    uint i = thread.x;
    if (i >= count) return;

    float weight = IniParams[88].x;
    if (weight == 0.0f) return;

    Vertex baseV = BaseVertices[i];
    Vertex shapeV = ShapeKeyVertices[i];
    Vertex cur = WorkVertices[i];
    cur.position += (shapeV.position - baseV.position) * weight;
    cur.normal += (shapeV.normal - baseV.normal) * weight;
    cur.tangent += (shapeV.tangent - baseV.tangent) * weight;
    WorkVertices[i] = cur;
}
