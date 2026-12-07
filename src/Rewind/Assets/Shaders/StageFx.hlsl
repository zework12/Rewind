// Effects over the whole picture: colour split, film grain, vignette, flash, black and white, dimming, negative.
// Compiled with: fxc /T ps_2_0 /E main /Fo StageFx.ps StageFx.hlsl
sampler2D input : register(s0);
float shift : register(c0);     // colour split, fraction of the width
float grain : register(c1);     // 0..1
float seed : register(c2);      // changes every frame
float vignette : register(c3);  // 0..1
float aspect : register(c4);
float flash : register(c5);     // 0..1 towards white
float mono : register(c6);      // 0..1 towards grey
float dim : register(c7);       // 0..1 towards black
float invert : register(c8);    // 0 or 1

float rand(float2 p)
{
    return frac(sin(dot(p, float2(12.9898, 78.233)) + seed) * 43758.5453);
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float4 c = tex2D(input, uv);
    float r = tex2D(input, uv + float2(shift, 0)).r;
    float b = tex2D(input, uv - float2(shift, 0)).b;
    float3 rgb = float3(r, c.g, b);

    rgb = lerp(rgb, 1 - rgb, invert);
    float l = dot(rgb, float3(0.2126, 0.7152, 0.0722));
    rgb = lerp(rgb, float3(l, l, l), mono);
    rgb *= 1 - dim;

    rgb += (rand(uv * 731.0) - 0.5) * grain * 0.35;

    float2 d = (uv - 0.5) * float2(aspect, 1.0);
    rgb *= saturate(1.0 - vignette * 1.6 * dot(d, d));

    rgb = lerp(rgb, float3(1, 1, 1), flash);
    return float4(saturate(rgb), 1);
}
