// One colour grade step, the same formulas as Editing/ColorGrade.cs (which bakes them into the export LUT).
// A clip uses two of these: the filter preset blended by its strength, then the manual correction with the vignette.
// Compiled with: fxc /T ps_2_0 /E main /Fo Grade.ps Grade.hlsl
sampler2D input : register(s0);
float4 gradeA : register(c0); // brightness, contrast, saturation, temperature
float4 gradeB : register(c1); // tint, highlights, shadows, fade
float4 gradeC : register(c2); // mono, sepia, shadow tone, highlight tone
float4 misc : register(c3);   // strength, vignette, aspect

static const float3 LumaW = float3(0.2126, 0.7152, 0.0722);
float3 grade(float3 c, float4 a, float4 b, float4 d)
{
    c.r += 0.12 * a.w;
    c.b -= 0.12 * a.w;
    c.g -= 0.08 * b.x;
    c.r += 0.03 * b.x;
    c.b += 0.03 * b.x;

    c += 0.22 * a.x;
    float k = a.y >= 0 ? 1 + a.y * 1.2 : 1 + a.y * 0.7;
    c = (c - 0.5) * k + 0.5;

    float lc = saturate(dot(c, LumaW));
    float sw = (1 - lc) * (1 - lc);
    float hw = lc * lc;
    c += 0.25 * b.z * sw + 0.25 * b.y * hw;
    float tone = 0.10 * (d.z * sw + d.w * hw);
    c.r += tone;
    c.b -= tone;

    float l = dot(c, LumaW);
    c = l + (c - l) * (1 + a.z);
    c = lerp(c, float3(l, l, l), d.x);
    float3 s = float3(dot(c, float3(0.393, 0.769, 0.189)), dot(c, float3(0.349, 0.686, 0.168)), dot(c, float3(0.272, 0.534, 0.131)));
    c = lerp(c, s, d.y);
    c = b.w * 0.22 + c * (1 - b.w * 0.32);
    return saturate(c);
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float4 px = tex2D(input, uv);
    float3 rgb = px.rgb / max(px.a, 0.0001);
    rgb = lerp(rgb, grade(rgb, gradeA, gradeB, gradeC), misc.x);
    float2 d = (uv - 0.5) * float2(misc.z, 1.0);
    rgb *= saturate(1.0 - misc.y * 1.6 * dot(d, d));
    return float4(rgb * px.a, px.a);
}
