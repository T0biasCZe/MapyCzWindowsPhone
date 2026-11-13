namespace MapyCzWpClientRT.Terrain3D.Gpu
{
    /// <summary>Terrain: the vertex shader, the altitude colour ramp and the three pixel shaders (ramp, per-chunk map, per-node map with the hillshade).</summary>
    internal static class TerrainHlsl
    {
        public const string Source = @"
// ---- terrain ----
struct TerrainVSIn
{
    float3 pos    : POSITION;
    float3 normal : NORMAL;
    float  elev   : TEXCOORD0;
    float2 uv     : TEXCOORD1;
};

struct TerrainVSOut
{
    float4 pos    : SV_POSITION;
    float3 normal : NORMAL0;
    float  elev   : TEXCOORD0;
    float  dist   : TEXCOORD1;
    float2 uv     : TEXCOORD2;
    float2 xz     : TEXCOORD3;
};

// Exaggeration scales Y only. A surface y = k*h(x,z) has normal proportional to
// (nx, ny/k, nz) where (nx, ny, nz) was the normal of y = h(x,z) - that is the whole reason the
// mesh stores UNexaggerated normals and the slider never needs a buffer rebuild.
TerrainVSOut VSTerrain(TerrainVSIn i)
{
    TerrainVSOut o;
    float3 p = float3(i.pos.x, (i.pos.y - CurveDrop(i.pos.x, i.pos.z)) * Exaggeration, i.pos.z);
    o.pos = mul(float4(p, 1.0), ViewProj);
    o.normal = normalize(float3(i.normal.x, i.normal.y / Exaggeration, i.normal.z));
    o.elev = i.elev;
    o.dist = length(p - CameraPos);
    o.uv = i.uv;
    o.xz = i.pos.xz;
    return o;
}

// Colour for terrain without a map tile, tuned to sit next to the mapy.cz outdoor map (light
// greens, cream fields, pale grey rock) rather than a dark hypsometric tint. Keyed on absolute
// altitude (metres) plus slope, so steep faces turn rock-grey and high ground whitens.
float3 Ramp(float elev, float ny)
{
    float3 field  = float3(0.86, 0.87, 0.74);   // lowland fields
    float3 forest = float3(0.60, 0.75, 0.52);   // forest
    float3 meadow = float3(0.70, 0.78, 0.57);   // sub-alpine meadow / dwarf pine
    float3 rock   = float3(0.80, 0.78, 0.74);   // bare rock
    float3 snow   = float3(0.97, 0.97, 0.99);   // snow
    float3 c = lerp(field, forest, saturate((elev - 300.0) / 400.0));
    c = lerp(c, meadow, saturate((elev - 1300.0) / 350.0));
    c = lerp(c, rock, saturate((elev - 1650.0) / 350.0));
    c = lerp(c, snow, saturate((elev - 1950.0) / 450.0));
    // Steep faces: bare rock above the valleys; snow does not cling to them.
    float steep = saturate((0.80 - ny) / 0.25) * saturate((elev - 700.0) / 500.0);
    float3 steepRock = lerp(rock * 0.92, snow * 0.9, saturate((elev - 2300.0) / 500.0) * 0.5);
    return lerp(c, steepRock, steep);
}

float4 PSTerrain(TerrainVSOut i) : SV_TARGET
{
    float3 n = normalize(i.normal);
    float diffuse = saturate(dot(n, -SunDir));
    float3 lit = Ramp(i.elev, n.y) * (AmbientColor + SunColor * diffuse);
    float fog = saturate(1.0 - exp(-i.dist * FogDensity));
    return float4(lerp(lit, FogColor, fog), 1.0);
}

// The draped map: a map tile sampled with the quadtree node's own UV transform.
Texture2D MapTex : register(t0);
SamplerState MapSampler : register(s0);

// Streaming-quadtree nodes: the node's own map tile, or a sub-rectangle of an ancestor's tile while
// the finer one is still being drawn. UvXform = (scaleU, scaleV, offsetU, offsetV).
cbuffer MapXform : register(b1)
{
    float4 UvXform;
};

// The map's relief shading is the same as the 2D map's hillshade (mapy.cz's own): a BLACK overlay whose opacity is
// zero on flat ground, so flat ground keeps the tile's colour, and grows with how steep the slope is and how far it
// turns from the light. The light is fixed to the SCREEN (upper right, 35 degrees up), not to the world, as in 2D.
// Slopes are exaggerated by K (8 x the style's shade-zFactor, about 11 at the 2D zoom 15) before the lighting.
float4 PSTerrainMap(TerrainVSOut i) : SV_TARGET
{
    float3 albedo = MapTex.Sample(MapSampler, i.uv * UvXform.xy + UvXform.zw).rgb;
    float3 n = normalize(i.normal);
    float ny = max(n.y, 0.05);
    float ge = -n.x / ny;                                   // rise per metre going east
    float gn = -n.z / ny;                                   // rise per metre going north
    float gRight = ge * ScreenAxes.x + gn * ScreenAxes.y;   // rise per metre going right on the screen
    float gDown = -(ge * ScreenAxes.z + gn * ScreenAxes.w); // rise per metre going down on the screen
    float3 n2 = normalize(float3(ShadeParams.x * gRight, ShadeParams.x * gDown, 1.0));
    float3 sun2 = float3(-0.57735, 0.57735, 0.57735);
    float diffuse = (1.0 - dot(n2, sun2)) * 0.5;
    float steep = 1.0 - pow(saturate(n2.z), 5.0);
    float f = diffuse * steep;
    float alpha = (f <= 0.5) ? lerp(0.0, ShadeParams.y, saturate(f / 0.5))
                             : lerp(ShadeParams.y, ShadeParams.z, saturate((f - 0.5) / 0.5));
    float3 lit = albedo * (1.0 - alpha);
    float fog = saturate(1.0 - exp(-i.dist * FogDensity));
    return float4(lerp(lit, FogColor, fog), 1.0);
}
";
    }
}
