float4x4 ViewProjection;
float3 Eye;
float3 CameraForward;
float3 ToKey;
float3 KeyColor;
float3 AmbientColor;
float3 FogColor;
float2 FogRange;
float2 Weather;

texture Albedo;
texture SurfaceMap;
sampler2D AlbedoSampler : register(s0) = sampler_state { Texture = <Albedo>; };
sampler2D SurfaceSampler : register(s1) = sampler_state { Texture = <SurfaceMap>; };

struct SurfaceInput
{
    float3 Position : POSITION0;
    float3 Normal : NORMAL0;
    float4 Tint : COLOR0;
    float2 UV : TEXCOORD0;
};

struct SurfaceVertex
{
    float4 Position : POSITION0;
    float3 World : TEXCOORD0;
    float3 Normal : TEXCOORD1;
    float2 UV : TEXCOORD2;
    float4 Tint : COLOR0;
};

SurfaceVertex SurfaceVS(SurfaceInput input)
{
    SurfaceVertex output;
    output.Position = mul(float4(input.Position, 1.0), ViewProjection);
    output.World = input.Position;
    output.Normal = input.Normal;
    output.UV = input.UV;
    output.Tint = input.Tint;
    return output;
}

float3 SafeUnit(float3 v)
{
    return v * rsqrt(max(dot(v, v), 0.000001));
}

// A screen-space product of world and UV derivatives shrinks quadratically
// as a surface fills the screen. It is not a world-length normal: a world
// epsilon would erase near-camera relief when changing resolution or zoom.
float3 ReliefAxis(float3 v)
{
    return v * rsqrt(max(dot(v, v), 1.0e-20));
}

float FifthPower(float v)
{
    float squared = v * v;
    return squared * squared * v;
}

float4 SurfacePS(float3 world : TEXCOORD0, float3 baseNormal : TEXCOORD1,
    float2 uv : TEXCOORD2, float4 tint : COLOR0) : COLOR0
{
    float3 normal = SafeUnit(baseNormal);
    float4 surface = tex2D(SurfaceSampler, uv);
    float3 albedo = tex2D(AlbedoSampler, uv).rgb * tint.rgb;
    float3 toEye = Eye - world;
    float3 eyeDirection = SafeUnit(toEye);

    // Wetter recesses and upper ledges, with light retained on rain streaks on vertical faces.
    float uphill = smoothstep(-0.15, 0.85, normal.y);
    float wet = Weather.x * saturate(surface.a * 1.3 - 0.26 + uphill * 0.35);
    wet *= lerp(0.37, 1.0, smoothstep(-0.70, 0.08, normal.y));
    float2 relief = (surface.rg * 2.0 - 1.0) * lerp(0.55, 0.33, wet);
    float3 dx = ddx(world);
    float3 dy = ddy(world);
    float2 ux = ddx(uv);
    float2 uy = ddy(uv);
    float handedness = sign(ux.x * uy.y - ux.y * uy.x);
    float3 tangent = ReliefAxis(dx * uy.y - dy * ux.y) * handedness;
    float3 bitangent = ReliefAxis(dy * ux.x - dx * uy.x) * handedness;
    normal = SafeUnit(normal - relief.x * tangent - relief.y * bitangent);

    float roughness = lerp(0.49 + surface.b * 0.40, 0.23 + surface.b * 0.24, wet);
    float3 halfway = SafeUnit(eyeDirection + ToKey);
    float nl = saturate(dot(normal, ToKey));
    float nv = max(0.04, saturate(dot(normal, eyeDirection)));
    float nh = saturate(dot(normal, halfway));
    float vh = saturate(dot(eyeDirection, halfway));
    float a2 = roughness * roughness;
    a2 *= a2;
    float d = nh * nh * (a2 - 1.0) + 1.0;
    float distribution = a2 / max(0.0001, 3.141593 * d * d);
    float k = roughness + 1.0;
    k = k * k * 0.125;
    float visibility = 0.25 / max(0.025, lerp(nv, 1.0, k) * lerp(nl, 1.0, k));
    float fresnel = 0.04 + 0.96 * FifthPower(1.0 - vh);
    float glint = min(2.0, distribution * visibility * fresnel) * nl;

    float3 lit = albedo * (AmbientColor + 0.93 * KeyColor * nl + float3(0.10, 0.11, 0.14));
    lit *= lerp(1.0, 0.62, wet);
    // The bright cloud bank provides a soft reflected lobe even when the sun is behind the viewer.
    float3 mirrorDirection = reflect(-eyeDirection, normal);
    float skyAmount = smoothstep(-0.22, 0.64, mirrorDirection.y);
    float skyFresnel = 0.042 + 0.48 * FifthPower(1.0 - nv);
    float3 skyReflection = lerp(float3(0.22, 0.29, 0.43), float3(0.50, 0.60, 0.78), skyAmount);
    float reflectedKey = smoothstep(0.28, 0.93, dot(mirrorDirection, ToKey));
    skyReflection += reflectedKey * float3(0.21, 0.13, 0.05);
    float pooledFilm = smoothstep(0.26, 0.72, wet);
    lit += skyReflection * skyFresnel * (0.11 + wet * 0.62 + pooledFilm * 0.52) * (0.25 + 0.75 * skyAmount);
    lit += KeyColor * glint * (0.16 + wet * 0.92) * (0.50 + 0.50 * tint.r);
    lit += float3(0.33, 0.47, 0.68) * Weather.y * (0.10 + wet * skyFresnel * 0.8);

    // Highlight shoulder in the existing LDR scene target.
    float3 excess = max(lit - 0.58, 0.0);
    lit = min(lit, 0.58) + excess / (1.0 + 1.65 * excess);
    float depth = dot(-toEye, CameraForward);
    float fog = saturate((depth - FogRange.x) * FogRange.y);
    return float4(lerp(lit, FogColor, fog), 1.0);
}

technique WetStone
{
    pass P0
    {
        VertexShader = compile vs_3_0 SurfaceVS();
        PixelShader = compile ps_3_0 SurfacePS();
    }
}
