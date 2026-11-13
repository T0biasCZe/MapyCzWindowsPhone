using System.Runtime.InteropServices;
using SharpDX;

namespace MapRender.D3D
{
    /// <summary>
    /// Matches Hillshade.hlsl's `cbuffer HillshadeConstants` layout exactly. First 48 bytes
    /// (three 16-byte rows: SunDirection+ShadeZFactor, the four opacity/precision floats,
    /// ElevTexelSize+padding) are the original plain-hillshade block - updating just
    /// SunDirection/ShadeZFactor and re-uploading the constant buffer is the whole "live
    /// relighting" mechanism Phase 4b exists for, no texture touch, no shader recompile.
    ///
    /// The remaining 176 bytes add the independent slope-color overlay
    /// (BR4-FORMAT-SPEC.md 11.4a's `normalToHillslopeColor`): SlopeZFactor/SlopeEnabled+pad
    /// (16 bytes), then SlopeKeys0/SlopeKeys1 matching the real shader's `ivec4 keys[2]` (32
    /// bytes - stored as float4 here and cast with (int) in HLSL, so this struct stays
    /// blittable without needing a hand-rolled Int4 type), then 8 SlopeColorN fields matching
    /// `vec4 colors[8]` (128 bytes). Ascending key order with "last satisfied wins" is the
    /// confirmed real algorithm; SlopeKeys0/1 MUST stay sorted ascending
    /// (SlopeKeys0.x &lt;= ... &lt;= SlopeKeys1.w) for that to behave correctly.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct HillshadeConstants
    {
        /// <summary>Confirmed exact default (BR4-FORMAT-SPEC.md section 11.4a):
        /// (-1,1,1)/sqrt(3) - azimuth 315 (NW), altitude ~35.26 degrees.</summary>
        public static readonly Vector3 DefaultSunDirection = new Vector3(-0.57735f, 0.57735f, 0.57735f);

        public Vector3 SunDirection;
        public float ShadeZFactor;

        public float Precision;
        public float CenterOpacity;
        public float MaxOpacity;
        public float CellSizeMeters;

        public Vector2 ElevTexelSize;
        private Vector2 _pad;

        /// <summary>Which sub-rect of the (possibly-shared) elevation texture this particular
        /// display tile should sample - one elevation tile's "core" (excluding its Overlap
        /// border) covers a 2^shift x 2^shift grid of display tiles at finer zooms
        /// (BR4-FORMAT-SPEC.md's hillshadeAndSlopeLayer dataZoom/tileZoom being coarser than
        /// the display zoom), so every elevation sample must be offset+scaled into just this
        /// tile's slice, not the whole texture - see HillshadeShaderSource.Hlsl's PSMain.
        /// Identity (offset=0, scale=1 - the whole texture) when shift=0 or for the standalone
        /// hillshadetest harness, which doesn't have this multi-tile-per-elevation-image
        /// situation at all.</summary>
        public Vector2 ElevUvOffset;
        public Vector2 ElevUvScale;

        public float SlopeZFactor;
        /// <summary>0 = slope-color overlay off (matches most real `has_N` presets, which have
        /// `slope-enabled="false"` below the mid zooms), non-zero = on.</summary>
        public float SlopeEnabled;
        private Vector2 _pad2;

        public Vector4 SlopeKeys0;
        public Vector4 SlopeKeys1;

        public Vector4 SlopeColor0;
        public Vector4 SlopeColor1;
        public Vector4 SlopeColor2;
        public Vector4 SlopeColor3;
        public Vector4 SlopeColor4;
        public Vector4 SlopeColor5;
        public Vector4 SlopeColor6;
        public Vector4 SlopeColor7;

        /// <summary>How many elevation texels wide the Sobel gradient's sampling step is (1.0
        /// = the raw, exact per-texel gradient). Widening this low-pass-filters the normal
        /// field, smoothing DEM-quantization "stepping"/terracing that's otherwise visible
        /// once one elevation texel spans many display pixels (small ElevUvScale) - a real,
        /// user-reported artifact even after DecodeElevationBilinear. The physical "run"
        /// distance (CellSizeMeters) scales together with this in the shader, so widening it
        /// doesn't change the overall shading calibration, only how local the gradient is.</summary>
        public float SmoothTexels;

        /// <summary>0..1: how strongly hillshade fades toward transparent in near-flat areas
        /// (hillNormal.z close to 1) specifically to hide residual DEM-terracing there, where
        /// it reads as fake relief rather than real shading - genuinely sloped terrain is
        /// mostly unaffected since its shading is dominated by the real gradient. 0 = no
        /// damping (identical to the original behavior).</summary>
        public float FlatDampStrength;

        /// <summary>(x=low, y=high) meters, on the RAW (un-zFactor-scaled) Sobel gradient
        /// magnitude - deliberately NOT based on the final normal's z-component (that was the
        /// original, wrong approach: `smoothstep(0.995,0.9995,hillNormal.z)` almost never
        /// triggered on real mountainous terrain - measured 3/65536 pixels differing between
        /// FlatDampStrength=0 and =1 via `Br4Decoder.exe flattest`, i.e. essentially a no-op).
        /// Below `x` meters of raw elevation difference across the Sobel footprint = treated
        /// as pure DEM-quantization/precision noise (full damping); above `y` = treated as a
        /// real terrain feature (no damping) - independent of the separately-uncertain
        /// CellSizeMeters/ShadeZFactor shading calibration, so it stays meaningful regardless
        /// of how those are tuned. NO SINGLE FIXED VALUE GENERALIZES: measured via
        /// `Br4Decoder.exe gradstats` that real gradMagnitude medians vary ~20x between real
        /// areas (rolling suburban terrain: median ~1.7m; a real alpine test tile: median
        /// ~42m) - this MUST be a live-adjustable per-area control (MainWindow's NoiseFloor
        /// slider), not a shader constant tuned once.</summary>
        public Vector2 NoiseFloorRange;

        /// <summary>
        /// PLACEHOLDER palette, NOT confirmed against real mapy.cz data - see
        /// BR4-FORMAT-SPEC.md 11.4a: `mat_slopeKeys`/`mat_slopeColors` are runtime shader
        /// uniforms populated from somewhere outside the wasm binary itself, and that source
        /// was never located. The *mechanism* here (8 ascending `(key, RGBA)` bands, keys on
        /// the 0..1000 "flatness score" `dot(normal,up)*1000` scale, last-satisfied-key wins)
        /// is confirmed exact. These specific keys/colors are a reasonable stand-in - a
        /// green-to-red steepness ramp keyed to real slope angles via v = 1000*cos(angle) -
        /// swap in the real palette here if it's ever recovered.
        /// </summary>
        public static void ApplyDefaultSlopePalette(ref HillshadeConstants c)
        {
            // key ~ 1000*cos(slopeAngle): 1000=flat(0deg), 0=vertical(90deg).
            c.SlopeKeys0 = new Vector4(-1000f, 259f, 500f, 643f);   // >=~75deg, >=~75deg, >=60deg, >=50deg
            c.SlopeKeys1 = new Vector4(766f, 866f, 940f, 985f);     // >=40deg, >=30deg, >=20deg, >=10deg

            c.SlopeColor0 = new Vector4(0.55f, 0.03f, 0.65f, 0.60f); // steepest (>~75deg): violet
            c.SlopeColor1 = new Vector4(0.85f, 0.10f, 0.10f, 0.55f); // >~75deg: red
            c.SlopeColor2 = new Vector4(0.90f, 0.45f, 0.05f, 0.50f); // >=60deg: orange
            c.SlopeColor3 = new Vector4(0.95f, 0.70f, 0.10f, 0.45f); // >=50deg: amber
            c.SlopeColor4 = new Vector4(0.95f, 0.90f, 0.20f, 0.35f); // >=40deg: yellow
            c.SlopeColor5 = new Vector4(0.75f, 0.90f, 0.30f, 0.22f); // >=30deg: yellow-green
            c.SlopeColor6 = new Vector4(0.55f, 0.85f, 0.40f, 0.10f); // >=20deg: pale green
            c.SlopeColor7 = new Vector4(0.0f, 0.0f, 0.0f, 0.0f);     // >=10deg (near flat): transparent
        }

        public static HillshadeConstants Default(int elevationWidth, int elevationHeight)
        {
            var c = new HillshadeConstants
            {
                SunDirection = DefaultSunDirection,
                ShadeZFactor = 1.4f,       // has_15's shade-zFactor - a reasonable mid-zoom default
                Precision = 0.1f,          // the style's universal <hillshadeAndSlope precision="0.1">
                CenterOpacity = 0.275f,    // has_15's center-opacity
                MaxOpacity = 0.45f,        // uniform across every real has_N preset
                CellSizeMeters = 20f,      // placeholder - real value is metersPerPixel(dataZoom, lat)
                ElevTexelSize = new Vector2(1f / elevationWidth, 1f / elevationHeight),
                SlopeZFactor = 1.9f,       // has_8's slope-zFactor - a reasonable mid-zoom default
                SlopeEnabled = 0f,         // off by default - opt-in, matches real has_N presets below has_8
                ElevUvOffset = Vector2.Zero,
                ElevUvScale = Vector2.One,
                SmoothTexels = 1.5f,
                FlatDampStrength = 0.7f,
                NoiseFloorRange = new Vector2(1.0f, 6.0f), // reasonable for gently-rolling terrain - see doc comment, tune via MainWindow's NoiseFloor slider per-area
            };
            ApplyDefaultSlopePalette(ref c);
            return c;
        }
    }
}
