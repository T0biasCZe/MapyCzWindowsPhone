using System.Runtime.InteropServices;
using SharpDX;

namespace MapyCzWpClientRT.Terrain3D.Gpu
{
    /// <summary>The per-frame constant buffer (register b0, vertex and pixel stage). Must match the
    /// cbuffer in <see cref="HlslCommon"/> field for field.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct FrameConstants
    {
        public Matrix ViewProj;
        public Vector3 CameraPos; public float Exaggeration;
        public Vector3 SunDir; public float FogDensity;
        public Vector3 SunColor; public float MinElev;
        public Vector3 AmbientColor; public float MaxElev;
        public Vector3 FogColor; public float Curvature;
        public Vector2 ViewportPx; public Vector2 _pad1;
        public Vector4 TexRect;          // minX, minZ, maxX, maxZ of the map-textured block
        public Vector4 ScreenAxes;       // screen-right and screen-forward as (x, z) in the world: right.x, right.z, fwd.x, fwd.z
        public Vector4 ShadeParams;      // hillshade: slope gain K, centre opacity, max opacity, unused
    }
}
