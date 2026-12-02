namespace MapyCzWpClientRT.Terrain3D.Gpu
{
    /// <summary>The frame constant buffer (register b0, shared by every shader) and the helpers every layer needs. ShaderLibrary puts this in front of each layer's source.</summary>
    internal static class HlslCommon
    {
        public const string Source = @"
cbuffer Frame : register(b0)
{
    matrix ViewProj;
    float3 CameraPos;    float Exaggeration;
    float3 SunDir;       float FogDensity;
    float3 SunColor;     float MinElev;
    float3 AmbientColor; float MaxElev;
    float3 FogColor;     float Curvature;     // 1 = real Earth, scaled by the page slider
    float2 ViewportPx;   float2 _pad1;
    float4 TexRect;      // minX, minZ, maxX, maxZ of the map-textured block (local metres)
    float4 ScreenAxes;   // right.x, right.z, fwd.x, fwd.z (world x = east, z = north)
    float4 ShadeParams;  // hillshade gain K, centre opacity, max opacity
};

// Drop of the ground below the tangent plane at the camera, in real metres: d^2 / 2R, times the
// slider. Applied before vertical exaggeration so the whole planet stretches consistently.
float CurveDrop(float x, float z)
{
    float2 d = float2(x, z) - CameraPos.xz;
    return Curvature * dot(d, d) * (0.5 / 6371000.0);
}
";
    }
}
