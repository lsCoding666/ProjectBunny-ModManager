// Universal DX12 Present 2D UI Overlay Shader (compatible with SinsOfSeven / VV_Mod_Maker draw_2d.hlsl)
Texture1D<float4> IniParams : register(t120);

#define SIZE IniParams[87].xy
#define OFFSET IniParams[87].zw

struct vs2ps {
    float4 pos : SV_Position0;
    float2 uv : TEXCOORD1;
};

#ifdef VERTEX_SHADER
void main(out vs2ps output, uint vertex : SV_VertexID)
{
    float2 BaseCoord, Offset;
    Offset.x = OFFSET.x * 2.0f - 1.0f;
    Offset.y = (1.0f - OFFSET.y) * 2.0f - 1.0f;
    BaseCoord.xy = float2(2.0f * SIZE.x, 2.0f * (-SIZE.y));
    switch (vertex) {
        case 0:
            output.pos.xy = float2(BaseCoord.x + Offset.x, BaseCoord.y + Offset.y);
            output.uv = float2(1.0f, 0.0f);
            break;
        case 1:
            output.pos.xy = float2(BaseCoord.x + Offset.x, 0.0f + Offset.y);
            output.uv = float2(1.0f, 1.0f);
            break;
        case 2:
            output.pos.xy = float2(0.0f + Offset.x, BaseCoord.y + Offset.y);
            output.uv = float2(0.0f, 0.0f);
            break;
        case 3:
            output.pos.xy = float2(0.0f + Offset.x, 0.0f + Offset.y);
            output.uv = float2(0.0f, 1.0f);
            break;
        default:
            output.pos.xy = 0.0f;
            output.uv = float2(0.0f, 0.0f);
            break;
    }
    output.pos.zw = float2(0.0f, 1.0f);
}
#endif

#ifdef PIXEL_SHADER
Texture2D<float4> tex : register(t100);

void main(vs2ps input, out float4 result : SV_Target0)
{
    uint width, height;
    tex.GetDimensions(width, height);
    if (!width || !height) discard;
    input.uv.y = 1.0f - input.uv.y;
    result = tex.Load(int3(input.uv.xy * float2(width, height), 0));
}
#endif
