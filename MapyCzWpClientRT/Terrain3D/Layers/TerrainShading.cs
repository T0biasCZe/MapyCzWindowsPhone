using System;
using SharpDX;

namespace MapyCzWpClientRT.Terrain3D.Layers
{
    /// <summary>
    /// The relief shading of the draped map, matched to the old 2D map's hillshade (mapy.cz's own): a BLACK overlay whose
    /// opacity is zero on flat ground, growing with how steep the slope is and how far it turns from the light. The
    /// settings per display zoom come from the style (hillshadeAndSlope has_5 .. has_16); they stay hard-coded here.
    /// </summary>
    internal static class TerrainShading
    {
        // shade-zFactor and centre opacity per display zoom 5 .. 16; max opacity is 0.45 throughout. Both opacities are
        // scaled by 0.6, as the 2D map does on request.
        private static readonly float[] ZFactor = { 18f, 13f, 10f, 6f, 5f, 3.5f, 3.2f, 2.3f, 2.1f, 1.8f, 1.4f, 1.2f };
        private static readonly float[] Center = { 0.20f, 0.20f, 0.24f, 0.28f, 0.28f, 0.32f, 0.32f, 0.32f, 0.32f, 0.275f, 0.275f, 0.275f };
        private const float OpacityScale = 0.6f, MaxOpacity = 0.45f;
        /// <summary>Slope gain in the tilted view: the geometry already shows the relief there, so a gentler gain than the top-down one.</summary>
        private const float GainTilted = 3.0f;

        /// <summary>Map zoom of the top-down view in the 2D map's terms (fractional); 15 when it cannot be told.</summary>
        public static double OrthoDisplayZoom(FrameInfo f)
        {
            if (f.Scene == null || f.Scene.Field == null || f.OrthoPxPerMeter <= 0f) return 15.0;
            double lat, lon;
            f.Scene.Field.LocalToLatLon(f.Camera.TargetX, f.Camera.TargetZ, out lat, out lon);
            double mpp = 1.0 / f.OrthoPxPerMeter;
            double equatorMpp = 40075016.686 * Math.Cos(lat * Math.PI / 180.0) / f.MapTileSize;
            return Math.Log(equatorMpp / mpp, 2);
        }

        /// <summary>The shader's ShadeParams: slope gain K, centre opacity, max opacity.</summary>
        public static Vector4 ParamsFor(FrameInfo f)
        {
            int zd = 15;
            if (f.Ortho) zd = (int)Math.Floor(OrthoDisplayZoom(f) + 0.5);
            int idx = Math.Max(5, Math.Min(16, zd)) - 5;
            float k = f.Ortho ? 8f * ZFactor[idx] : GainTilted;
            return new Vector4(k, Center[idx] * OpacityScale, MaxOpacity * OpacityScale, 0f);
        }
    }
}
