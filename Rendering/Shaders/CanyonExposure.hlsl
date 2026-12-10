float2 Exposure;
float3 Sampling;
texture SceneColor;
sampler2D SceneSampler : register(s0) = sampler_state { Texture = <SceneColor>; };

struct ScreenVertex
{
    float4 Position : POSITION0;
    float2 UV : TEXCOORD0;
};

ScreenVertex GradeVS(float3 position : POSITION0, float2 uv : TEXCOORD0)
{
    ScreenVertex output;
    output.Position = float4(position, 1.0);
    output.UV = uv;
    return output;
}

float EdgeLuma(float3 value)
{
    return dot(max(value, 0.0), float3(0.2126, 0.7152, 0.0722));
}

float3 FilterEdges(float2 uv, float3 center)
{
    float2 pixel = Sampling.xy;
    float middle = EdgeLuma(center);
    // Four bilinear footprints share their color with the orientation-independent
    // resolve. Thin, symmetric features have no signed gradient at their center.
    float2 radius = 0.70 * pixel;
    float3 cnw = tex2D(SceneSampler, uv + radius * float2(-1.0, -1.0)).rgb;
    float3 cne = tex2D(SceneSampler, uv + radius * float2( 1.0, -1.0)).rgb;
    float3 csw = tex2D(SceneSampler, uv + radius * float2(-1.0,  1.0)).rgb;
    float3 cse = tex2D(SceneSampler, uv + radius * float2( 1.0,  1.0)).rgb;
    float nw = EdgeLuma(cnw), ne = EdgeLuma(cne);
    float sw = EdgeLuma(csw), se = EdgeLuma(cse);
    float dark = min(middle, min(min(nw, ne), min(sw, se)));
    float bright = max(middle, max(max(nw, ne), max(sw, se)));
    float threshold = max(0.034, bright * 0.16);
    float edge = smoothstep(threshold, threshold + 0.048, bright - dark);

    float2 direction = float2(-(nw + ne - sw - se), nw + sw - ne - se);
    float span = max(bright - dark, 0.0001);
    float coherence = max(abs(direction.x), abs(direction.y)) / (2.0 * span);
    float stabilizer = max(0.008, (nw + ne + sw + se) * 0.022);
    direction /= min(abs(direction.x), abs(direction.y)) + stabilizer;
    direction = clamp(direction, -4.0, 4.0) * pixel;
    float3 a = tex2D(SceneSampler, uv - direction / 6.0).rgb;
    float3 b = tex2D(SceneSampler, uv + direction / 6.0).rgb;
    float3 along = (a + b) * 0.5;
    float alongLuma = EdgeLuma(along);
    float insideRange = step(dark, alongLuma) * step(alongLuma, bright);
    float3 directed = lerp(center, along, 0.78 * edge * insideRange);
    float ringLo = min(min(nw, ne), min(sw, se));
    float ringHi = max(max(nw, ne), max(sw, se));
    float excursion = max(0.0, max(middle - ringHi, ringLo - middle)) / span;
    float ambiguous = (1.0 - smoothstep(0.22, 0.70, coherence)) * smoothstep(0.10, 0.65, excursion);
    float3 neighborhood = 0.25 * (cnw + cne + csw + cse);
    return lerp(directed, neighborhood, edge * (0.32 + 0.08 * ambiguous));
}

float4 GradeColor(float3 scene)
{
    scene = max(scene, 0.0) * Exposure.x;
    float luminance = dot(scene, float3(0.2126, 0.7152, 0.0722));
    float excess = max(luminance - 0.58, 0.0);
    float shoulder = min(luminance, 0.58) + excess / (1.0 + 1.9 * excess);
    float toe = 1.0 + 0.10 * (1.0 - smoothstep(0.02, 0.38, luminance));
    scene *= shoulder * toe / max(0.0001, luminance);

    float shadow = 1.0 - smoothstep(0.0, 0.28, shoulder);
    scene += float3(0.003, 0.007, 0.011) * shadow * Exposure.y;
    // Preserve the hue of bright bulbs and lightning when the display approaches white.
    float peak = max(scene.r, max(scene.g, scene.b));
    float overflow = max(0.0, peak - 0.96);
    scene *= (min(peak, 0.96) + overflow / (1.0 + 24.0 * overflow)) / max(0.0001, peak);
    return float4(saturate(scene), 1.0);
}

float4 GradePS(float2 uv : TEXCOORD0) : COLOR0
{
    return GradeColor(FilterEdges(uv, tex2D(SceneSampler, uv).rgb));
}

float4 GradeOnlyPS(float2 uv : TEXCOORD0) : COLOR0
{
    return GradeColor(tex2D(SceneSampler, uv).rgb);
}

technique ExposureGrade
{
    pass P0
    {
        VertexShader = compile vs_3_0 GradeVS();
        PixelShader = compile ps_3_0 GradePS();
    }
}

technique ExposureGradeFast
{
    pass P0
    {
        VertexShader = compile vs_3_0 GradeVS();
        PixelShader = compile ps_3_0 GradeOnlyPS();
    }
}
