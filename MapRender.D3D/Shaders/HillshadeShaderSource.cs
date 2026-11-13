namespace MapRender.D3D
{
    /// <summary>
    /// Phase 4b: the real-time GPU hillshade shader, HLSL text embedded as a C# string and
    /// compiled at runtime via SharpDX.D3DCompiler. Compiling from source at runtime (rather
    /// than the plan's eventual precompiled-.cso-via-fxc approach) is a deliberate, called-out
    /// simplification for THIS bring-up/verification pass - see RENDERER-PLAN.md's Phase 4b
    /// section for why the shipped WP8.1 build should move to precompiled bytecode later
    /// (offline compilation control, no runtime D3DCompiler dependency on the phone).
    ///
    /// Implements RENDERER-PLAN.md's confirmed Phase 4 algorithm directly (see
    /// BR4-FORMAT-SPEC.md section 11.4a for the full derivation from the wasm decompile):
    /// elevation decode, a Sobel-gradient normal (this project's own one-shot-per-tile
    /// choice - real mapy.cz bakes an intermediate normal-map PNG on the CPU first and
    /// re-shades from THAT every frame; going straight from the elevation texture to the
    /// normal is equivalent output for a single static tile, just without that intermediate
    /// asset), the confirmed sun vector, and the confirmed two-segment opacity ramp.
    ///
    /// The exact Sobel sign/scale convention here (dx from a rightward-increasing kernel, dy
    /// from a downward-increasing kernel) is the textbook form, NOT independently confirmed
    /// against the real wasm the way the alpha ramp and sun vector are - RENDERER-PLAN.md's
    /// own verification note already accounts for this: flipping the sun azimuth by 180 must
    /// visibly invert ridges/valleys, which also catches a wrong-sign gradient here.
    ///
    /// PHONE-HILLSHADE-PLAN.md (separate-overlay rewrite) Stage 1 - PSMain's shading math (up
    /// through outRgb/outAlpha) is factored into the shared ComputeHillshade function below so
    /// it can feed two entry points: PSMain keeps today's opaque vector-blended output
    /// (MapRender.TestApp's desktop viewer and the original baked-into-tile phone port both
    /// still work unchanged), and the new PSMainTranslucent just returns the shading result
    /// directly as float4(outRgb, outAlpha) - no VectorTex sampling at all - for the phone's
    /// new separate-overlay HillshadeModule, which has no vector tile pixels to blend against.
    /// </summary>
    internal static class HillshadeShaderSource
    {
        public const string Hlsl = @"
Texture2D ElevationTex : register(t0);
Texture2D VectorTex : register(t1);
SamplerState PointSampler : register(s0);

cbuffer HillshadeConstants : register(b0)
{
    float3 SunDirection;
    float ShadeZFactor;
    float Precision;
    float CenterOpacity;
    float MaxOpacity;
    float CellSizeMeters;
    float2 ElevTexelSize;
    float2 _Pad;
    float2 ElevUvOffset;  // sub-rect of ElevationTex this display tile should sample (see HillshadeConstants.cs)
    float2 ElevUvScale;
    float SlopeZFactor;
    float SlopeEnabled;
    float2 _Pad2;
    float4 SlopeKeys0;   // matches the real shader's ivec4 keys[2] (cast to int below)
    float4 SlopeKeys1;
    float4 SlopeColor0;  // matches the real shader's vec4 colors[8], ascending-key order
    float4 SlopeColor1;
    float4 SlopeColor2;
    float4 SlopeColor3;
    float4 SlopeColor4;
    float4 SlopeColor5;
    float4 SlopeColor6;
    float4 SlopeColor7;
    float SmoothTexels;      // widens the Sobel step to low-pass-filter DEM terracing (see HillshadeConstants.cs)
    float FlatDampStrength;  // 0..1: fade shading toward transparent in near-flat/low-signal areas
    float2 NoiseFloorRange;  // (low,high) meters on the RAW Sobel gradient magnitude - see HillshadeConstants.cs
};

struct VSIn
{
    float2 pos : POSITION;
    float2 uv  : TEXCOORD0;
};

struct VSOut
{
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};

// A real (tiny, 6-vertex) fullscreen quad, not the usual SV_VertexID trick - confirmed the
// offline shader compiler flatly rejects SV_VertexID as an input semantic when targeting
// vs_4_0_level_9_3 (X4555), unlike full shader model 4/5 profiles. Feature level 9.x simply
// doesn't have it as a real input.
VSOut VSMain(VSIn i)
{
    VSOut o;
    o.pos = float4(i.pos, 0.0, 1.0);
    o.uv = i.uv;
    return o;
}

// Confirmed exact (BR4-FORMAT-SPEC.md section 11.4a): elev_m = ((R<<16|G<<8|B) * precision) - 10000.
// R/G/B come back from Sample() as [0,1] floats (R8G8B8A8Unorm) - *255 and round to recover
// the exact original byte values before packing, so there's no precision loss versus the
// integer math the real decoder does.
float DecodeElevation(float2 uv)
{
    float3 c = ElevationTex.Sample(PointSampler, uv).rgb;
    float r = round(c.r * 255.0);
    float g = round(c.g * 255.0);
    float b = round(c.b * 255.0);
    return (r * 65536.0 + g * 256.0 + b) * Precision - 10000.0;
}

// Manually-interpolated bilinear elevation sample - decode 4 whole texels first, THEN
// interpolate the resulting float elevations, rather than letting the GPU hardware-filter
// the raw encoded texture. Hardware bilinear on ElevationTex directly would be WRONG: R/G/B
// each encode a different byte of one packed 24-bit integer (see DecodeElevation), so
// filtering the channels independently corrupts the value at any texel pair that crosses a
// byte-carry boundary (e.g. B rolling 255->0 while G increments) - a real, if intermittent,
// glitch. Decoding first avoids that entirely, at the cost of 4x the texture fetches per
// sample - trivial for a single 256x256 tile. This is what fixes the visible 'stepping' at
// high display zooms: one elevation texel there covers many display pixels (this display
// tile is a small crop of a texture shared by several coarser-zoom siblings - see
// ElevUvOffset/ElevUvScale), so point-sampling made every elevation texel's edge a hard
// visible block boundary in the shaded output.
float DecodeElevationBilinear(float2 uv)
{
    float2 texelPos = uv / ElevTexelSize - 0.5;
    float2 texelFloor = floor(texelPos);
    float2 frac = texelPos - texelFloor;

    float2 uv00 = (texelFloor + 0.5) * ElevTexelSize;
    float2 uv10 = uv00 + float2(ElevTexelSize.x, 0.0);
    float2 uv01 = uv00 + float2(0.0, ElevTexelSize.y);
    float2 uv11 = uv00 + ElevTexelSize;

    float e00 = DecodeElevation(uv00);
    float e10 = DecodeElevation(uv10);
    float e01 = DecodeElevation(uv01);
    float e11 = DecodeElevation(uv11);

    float eTop = lerp(e00, e10, frac.x);
    float eBottom = lerp(e01, e11, frac.x);
    return lerp(eTop, eBottom, frac.y);
}

// normalToHillslopeColor, straight from the real GLSL source (BR4-FORMAT-SPEC.md 11.4a):
// v = dot(normal, up) on a 0..1000 'flatness score' scale (1000 = dead flat, 0 = vertical);
// walk the 8 ascending (key, color) bands, last-satisfied (highest) key wins. Real palette
// values were never located (see HillshadeConstants.cs's doc comment) - this is a
// placeholder green-to-red steepness ramp, but the lookup mechanism itself is confirmed
// exact.
float4 LookupSlopeColor(float3 slopeNormal)
{
    float v = dot(slopeNormal, float3(0.0, 0.0, 1.0)) * 1000.0;

    float4 color = SlopeColor0;
    if (v >= SlopeKeys0.x) color = SlopeColor0;
    if (v >= SlopeKeys0.y) color = SlopeColor1;
    if (v >= SlopeKeys0.z) color = SlopeColor2;
    if (v >= SlopeKeys0.w) color = SlopeColor3;
    if (v >= SlopeKeys1.x) color = SlopeColor4;
    if (v >= SlopeKeys1.y) color = SlopeColor5;
    if (v >= SlopeKeys1.z) color = SlopeColor6;
    if (v >= SlopeKeys1.w) color = SlopeColor7;
    return color;
}

// PHONE-HILLSHADE-PLAN.md Stage 1 - everything PSMain used to compute before its final
// vector-blend, factored out so both PSMain (opaque) and PSMainTranslucent (overlay) share
// one implementation instead of two copies drifting apart.
void ComputeHillshade(VSOut i, out float3 outRgb, out float outAlpha)
{
    // SmoothTexels widens the gradient step beyond the raw 1-texel spacing to low-pass-filter
    // DEM-quantization terracing (real, reported artifact even with bilinear-decoded taps -
    // bilinear only interpolates BETWEEN texels, it doesn't add resolution the source DEM
    // doesn't have). The 'run' distance (CellSizeMeters, below) scales together with this so
    // the rise-over-run ratio - and therefore the overall shading calibration - is unchanged.
    float2 t = ElevTexelSize * SmoothTexels;
    float cellSize = CellSizeMeters * SmoothTexels;

    // Map this display tile's own [0,1] UV into its sub-rect of the (possibly-shared)
    // elevation texture - see HillshadeConstants.cs's ElevUvOffset/ElevUvScale doc comment.
    // The Sobel step size (t, below) stays in raw-texel units regardless of this sub-rect -
    // it's still the same underlying elevation texture, just a smaller region of it.
    float2 baseUv = ElevUvOffset + i.uv * ElevUvScale;

    float hL  = DecodeElevationBilinear(baseUv + float2(-t.x,  0.0));
    float hR  = DecodeElevationBilinear(baseUv + float2( t.x,  0.0));
    float hU  = DecodeElevationBilinear(baseUv + float2( 0.0, -t.y));
    float hD  = DecodeElevationBilinear(baseUv + float2( 0.0,  t.y));
    float hUL = DecodeElevationBilinear(baseUv + float2(-t.x, -t.y));
    float hUR = DecodeElevationBilinear(baseUv + float2( t.x, -t.y));
    float hDL = DecodeElevationBilinear(baseUv + float2(-t.x,  t.y));
    float hDR = DecodeElevationBilinear(baseUv + float2( t.x,  t.y));

    // Standard 3x3 Sobel kernel - see the doc comment's note on this being the one
    // unconfirmed-against-real-code piece of this shader. Left unscaled here (raw dx/dy) so
    // hillshade and slope-color can each apply their OWN zFactor to the same gradient below,
    // matching the real two-normal-computations-per-pixel structure (BR4-FORMAT-SPEC.md
    // 11.4a: shade-zFactor vs slope-zFactor are independent style attributes).
    float dx = (hUR + 2.0 * hR + hDR) - (hUL + 2.0 * hL + hDL);
    float dy = (hDL + 2.0 * hD + hDR) - (hUL + 2.0 * hU + hUR);

    float3 hillNormal = normalize(float3(dx * ShadeZFactor, dy * ShadeZFactor, cellSize));

    // normalToHillshadeAlpha, straight from the real GLSL source (BR4-FORMAT-SPEC.md 11.4a).
    float diffuseDot = (1.0 - dot(hillNormal, SunDirection)) * 0.5;

    float3 reflectVec = 2.0 * hillNormal.z * hillNormal + float3(0.0, 0.0, -1.0);
    float specularDot = saturate(dot(hillNormal, reflectVec));
    float spec2 = specularDot * specularDot;
    float spec4 = spec2 * spec2;
    float spec5 = spec4 * specularDot;
    specularDot = 1.0 - spec5;

    float finalFactor = diffuseDot * specularDot;

    float hillAlpha;
    if (finalFactor <= 0.5)
        hillAlpha = lerp(0.0, CenterOpacity, saturate(finalFactor / 0.5));
    else
        hillAlpha = lerp(CenterOpacity, MaxOpacity, saturate((finalFactor - 0.5) / 0.5));

    // Fade shading toward transparent wherever the RAW (un-zFactor-scaled) Sobel gradient
    // magnitude is small - i.e. near the DEM's own quantization/precision noise floor, in
    // real meters, independent of the separately-uncertain CellSizeMeters/ShadeZFactor
    // shading calibration. NOT based on the final normal's z-component - that was tried first
    // and measured (Br4Decoder.exe flattest) to almost never trigger on real mountainous
    // terrain, since ShadeZFactor scaling pushes hillNormal.z away from 1 even for what is,
    // in raw elevation terms, still just DEM noise.
    float gradMagnitude = length(float2(dx, dy));
    float flatFade = 1.0 - smoothstep(NoiseFloorRange.x, NoiseFloorRange.y, gradMagnitude);
    hillAlpha *= (1.0 - flatFade * FlatDampStrength);

    // Slope-color: an independent overlay drawn in front of hillshade, standard premultiplied
    // 'over' compositing (BR4-FORMAT-SPEC.md 11.4a) - source=slopeColor (premultiplied),
    // dest=hillshade treated as black premultiplied by hillAlpha (dest.rgb contributes 0).
    float4 slopeColor = float4(0.0, 0.0, 0.0, 0.0);
    if (SlopeEnabled > 0.5)
    {
        float3 slopeNormal = normalize(float3(dx * SlopeZFactor, dy * SlopeZFactor, cellSize));
        slopeColor = LookupSlopeColor(slopeNormal);
    }

    outAlpha = slopeColor.a + (1.0 - slopeColor.a) * hillAlpha;
    outRgb = (outAlpha > 0.0001) ? saturate((slopeColor.rgb * slopeColor.a) / outAlpha) : float3(0.0, 0.0, 0.0);
}

float4 PSMain(VSOut i) : SV_TARGET
{
    float3 outRgb;
    float outAlpha;
    ComputeHillshade(i, outRgb, outAlpha);

    float3 vectorColor = VectorTex.Sample(PointSampler, i.uv).rgb;
    float3 finalColor = lerp(vectorColor, outRgb, outAlpha);
    return float4(finalColor, 1.0);
}

// PHONE-HILLSHADE-PLAN.md Stage 1 - the separate-overlay entry point: returns the shading
// result directly as a straight (non-premultiplied) alpha color, no VectorTex sample at all.
// HillshadeModule composites this over the vector tiles itself, via normal WriteableBitmap
// alpha blending on the UI thread (same alpha-blit contract every other overlay layer in this
// app already uses) - this shader has no vector pixels to blend against any more.
float4 PSMainTranslucent(VSOut i) : SV_TARGET
{
    float3 outRgb;
    float outAlpha;
    ComputeHillshade(i, outRgb, outAlpha);
    return float4(outRgb, outAlpha);
}
";
    }
}
