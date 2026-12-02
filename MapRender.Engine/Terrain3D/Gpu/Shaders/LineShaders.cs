namespace MapyCzWpClientRT.Terrain3D.Gpu
{
    /// <summary>Lines laid on the ground (cable cars, lifts, metro, later routes): a ribbon of constant screen width.</summary>
    internal static class LineHlsl
    {
        public const string Source = @"
// ---- POI lines (cable cars, lifts, metro lines): a ribbon of constant screen width along the ground ----
struct LineVSIn
{
    float3 a   : POSITION;       // segment start (world)
    float3 b   : TEXCOORD0;      // segment end (world)
    float4 prm : TEXCOORD1;      // x = which end this vertex is (0 / 1), y = side (-1 / +1), z = half width in px
    float4 col : COLOR0;
};

struct LineVSOut
{
    float4 pos : SV_POSITION;
    float4 col : COLOR0;
};

LineVSOut VSLine(LineVSIn i)
{
    LineVSOut o;
    float3 pa = float3(i.a.x, (i.a.y - CurveDrop(i.a.x, i.a.z)) * Exaggeration, i.a.z);
    float3 pb = float3(i.b.x, (i.b.y - CurveDrop(i.b.x, i.b.z)) * Exaggeration, i.b.z);
    float4 ca = mul(float4(pa, 1.0), ViewProj);
    float4 cb = mul(float4(pb, 1.0), ViewProj);
    float2 sa = ca.xy / max(ca.w, 0.01) * ViewportPx * 0.5;
    float2 sb = cb.xy / max(cb.w, 0.01) * ViewportPx * 0.5;
    float2 d = sb - sa;
    float len = length(d);
    d = (len > 0.0001) ? d / len : float2(1.0, 0.0);
    float2 n = float2(-d.y, d.x);
    float endSel = i.prm.x;
    float4 c = lerp(ca, cb, endSel);
    float3 p = lerp(pa, pb, endSel);
    float2 off = n * (i.prm.y * i.prm.z) + d * ((endSel * 2.0 - 1.0) * i.prm.z);
    float3 toEye = CameraPos - p;
    float dEye = max(length(toEye), 1.0);
    float4 clipD = mul(float4(p + toEye / dEye * (dEye * 0.02 + 6.0), 1.0), ViewProj);
    c.xy += off * (2.0 / ViewportPx) * c.w;
    c.z = clipD.z / max(clipD.w, 0.01) * c.w;
    o.pos = c;
    o.col = i.col;
    return o;
}

float4 PSLine(LineVSOut i) : SV_TARGET
{
    return i.col;
}
";
    }
}
