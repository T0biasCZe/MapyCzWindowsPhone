namespace MapyCzWpClientRT.Terrain3D.Gpu
{
    /// <summary>Map text: glyph quads from the atlas (R = fill coverage, G = halo coverage), premultiplied output.</summary>
    internal static class TextHlsl
    {
        public const string Source = @"
// ---- map text (glyph quads from the atlas; R = fill coverage, G = halo coverage) ----
struct TextVSIn
{
    float2 pos  : POSITION;      // screen pixels, y down
    float2 uv   : TEXCOORD0;
    float4 fill : TEXCOORD1;
    float4 halo : TEXCOORD2;
};

struct TextVSOut
{
    float4 pos  : SV_POSITION;
    float2 uv   : TEXCOORD0;
    float4 fill : TEXCOORD1;
    float4 halo : TEXCOORD2;
};

TextVSOut VSText(TextVSIn i)
{
    TextVSOut o;
    o.pos = float4(i.pos.x / ViewportPx.x * 2.0 - 1.0, 1.0 - i.pos.y / ViewportPx.y * 2.0, 0.0, 1.0);
    o.uv = i.uv; o.fill = i.fill; o.halo = i.halo;
    return o;
}

Texture2D GlyphTex : register(t0);
SamplerState GlyphSampler : register(s0);

float4 PSText(TextVSOut i) : SV_TARGET
{
    float2 c = GlyphTex.Sample(GlyphSampler, i.uv).rg;
    float af = i.fill.a * c.x;
    float ah = i.halo.a * c.y * (1.0 - af);
    return float4(i.fill.rgb * af + i.halo.rgb * ah, af + ah);      // premultiplied
}
";
    }
}
