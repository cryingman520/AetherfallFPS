float4x4 ViewProjection;
float3 Eye;
float3 ToKey;
float3 FogTint;
float3 Atmosphere;

struct FogVertex
{
    float4 Position : POSITION0;
    float3 World : TEXCOORD0;
    float Thickness : TEXCOORD1;
};

FogVertex FogVS(float3 position : POSITION0, float2 step : TEXCOORD0)
{
    FogVertex output;
    output.Position = mul(float4(position, 1.0), ViewProjection);
    output.World = position;
    output.Thickness = step.x;
    return output;
}

float4 FogPS(float3 world : TEXCOORD0, float slice : TEXCOORD1) : COLOR0
{
    float seconds = Atmosphere.x;
    float wet = Atmosphere.y;
    float water = Atmosphere.z;
    float height = max(0.0, world.y - water);
    float vertical = exp(-height * (0.19 - wet * 0.055));
    vertical *= smoothstep(-0.12, 0.92, world.y - water) * (1.0 - smoothstep(8.0, 11.4, height));
    float x = world.x + 5.0 * sin(0.027 * world.z);
    float shore = (1.0 - smoothstep(21.0, 47.0, abs(x))) *
        smoothstep(-53.0, -37.0, world.z) * (1.0 - smoothstep(40.0, 62.0, world.z));
    float wisps = sin(world.x * 0.22 + world.z * 0.087 + world.y * 0.61 - seconds * 0.25) *
        sin(world.z * 0.17 - world.y * 0.33 + seconds * 0.13);
    float eddies = sin(world.x * 0.43 - world.z * 0.23 - world.y * 0.58 + seconds * 0.39);
    // Center the existing spray lobe where the rendered east-bank chute enters the lake.
    float feetOfFalls = exp(-dot((world.xz - float2(14.5, -4.7)) * float2(0.11, 0.055),
        (world.xz - float2(14.5, -4.7)) * float2(0.11, 0.055)));
    float density = shore * vertical * (0.60 + 0.22 * wisps + 0.11 * eddies + 0.26 * feetOfFalls);
    density *= smoothstep(1.5, 6.5, length(world - Eye));
    float3 ray = normalize(world - Eye);
    float towardSun = saturate(dot(ray, ToKey));
    float phase = towardSun * towardSun;
    phase *= phase;
    float3 tint = FogTint + float3(0.28, 0.20, 0.09) * phase * (1.0 - 0.80 * wet);
    float alpha = 1.0 - exp(-density * slice * (0.047 + wet * 0.035));
    return float4(tint, saturate(alpha));
}

technique ValleyFog
{
    pass P0
    {
        VertexShader = compile vs_3_0 FogVS();
        PixelShader = compile ps_3_0 FogPS();
    }
}
