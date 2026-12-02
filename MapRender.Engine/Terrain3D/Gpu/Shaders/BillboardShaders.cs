namespace MapyCzWpClientRT.Terrain3D.Gpu
{
    /// <summary>Camera-facing billboards (POI icons, summit labels): the quad is built in clip space so it keeps a constant pixel size.</summary>
    internal static class BillboardHlsl
    {
        public const string Source = @"
// ---- POI billboards ----
struct BBVSIn
{
    float3 anchor : POSITION;
    float2 corner : TEXCOORD0;   // screen pixels from the anchor, y up
    float2 uv     : TEXCOORD1;
};

struct BBVSOut
{
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};

// The quad is built in CLIP space: project the anchor, then push the corner out by a fixed
// number of pixels (scaled by w so it survives the perspective divide). That keeps icons a
// constant on-screen size like map icons, and always facing the camera, with no per-icon CPU
// work per frame.
BBVSOut VSBillboard(BBVSIn i)
{
    BBVSOut o;
    float3 p = float3(i.anchor.x, (i.anchor.y - CurveDrop(i.anchor.x, i.anchor.z)) * Exaggeration, i.anchor.z);
    float4 clip = mul(float4(p, 1.0), ViewProj);
    // Depth comes from a point pulled toward the camera (4% of the distance + 15 m), so the slope the icon
    // stands on - which is nearer the camera than the anchor when looking down - does not cut into it.
    // A ridge in front of the icon is still far nearer than that and still hides it.
    float3 toEye = CameraPos - p;
    float dEye = max(length(toEye), 1.0);
    float4 clipD = mul(float4(p + toEye / dEye * (dEye * 0.04 + 15.0), 1.0), ViewProj);
    clip.xy += i.corner * (2.0 / ViewportPx) * clip.w;
    clip.z = clipD.z / clipD.w * clip.w;
    o.pos = clip;
    o.uv = i.uv;
    return o;
}

Texture2D IconTex : register(t0);
SamplerState IconSampler : register(s0);

float4 PSBillboard(BBVSOut i) : SV_TARGET
{
    return IconTex.Sample(IconSampler, i.uv);
}
";
    }
}
