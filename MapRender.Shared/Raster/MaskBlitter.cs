using System;
using MapRender.Text;

namespace MapRender.Raster
{
    /// <summary>
    /// Rotated, bilinear-sampled blit of an alpha-only <see cref="GlyphMask"/>, tinted with a
    /// solid colour at draw time - see PHONE-TEXT-RASTER-PLAN.md's Stage 2. Same inverse-
    /// transform-sampling shape as <see cref="SpriteBlitter"/>.Blit (reused deliberately, not
    /// reinvented), but:
    ///  - samples a single coverage byte instead of an RGBA sprite pixel,
    ///  - uses BILINEAR sampling, not nearest-neighbor - SpriteBlitter's nearest-neighbor is
    ///    fine for map icons but visibly rough on rotated small text, and curved labels are
    ///    rotated by definition (the plan's Stage 2 explicitly calls this out),
    ///  - tints every sampled coverage value with one fixed colour rather than reading colour
    ///    from the source - the whole point of keeping GlyphAtlas alpha-only is that the same
    ///    cached mask can be blitted in any fill/halo colour without a separate cache entry.
    /// </summary>
    public static class MaskBlitter
    {
        /// <param name="center">Destination position of the mask's own centre, in target
        /// buffer pixels - same convention as SpriteBlitter.Blit's `center`.</param>
        /// <param name="rotationRadians">Clockwise rotation (screen space) about `center` - same
        /// sign convention as SpriteBlitter.Blit (and, before this stage, the XAML
        /// RotateTransform.Angle curved labels used, so callers porting that placement math over
        /// don't need to renegotiate the sign).</param>
        /// <param name="colorArgb">0xAARRGGBB, straight alpha - RGB tints every covered pixel;
        /// the alpha channel further attenuates the mask's own per-pixel coverage, so a
        /// semi-transparent fill colour still works, not just fully-opaque ones.</param>
        public static void BlitMask(PixelBuffer target, GlyphMask mask, Vec2 center, float rotationRadians, uint colorArgb)
        {
            if (mask == null || mask.Width <= 0 || mask.Height <= 0 || mask.Coverage.Length == 0) return;

            byte colorA = (byte)(colorArgb >> 24), colorR = (byte)(colorArgb >> 16), colorG = (byte)(colorArgb >> 8), colorB = (byte)colorArgb;
            if (colorA == 0) return;

            float cos = (float)Math.Cos(rotationRadians);
            float sin = (float)Math.Sin(rotationRadians);
            float halfW = mask.Width / 2f;
            float halfH = mask.Height / 2f;
            float maxExtent = (float)Math.Sqrt(halfW * halfW + halfH * halfH) + 1f;

            int minX = Math.Max(0, (int)Math.Floor(center.X - maxExtent));
            int maxX = Math.Min(target.Width - 1, (int)Math.Ceiling(center.X + maxExtent));
            int minY = Math.Max(0, (int)Math.Floor(center.Y - maxExtent));
            int maxY = Math.Min(target.Height - 1, (int)Math.Ceiling(center.Y + maxExtent));

            for (int y = minY; y <= maxY; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    float dx = x + 0.5f - center.X;
                    float dy = y + 0.5f - center.Y;
                    // Inverse of SpriteBlitter's forward mapping - see its own comment.
                    float rx = dx * cos + dy * sin;
                    float ry = -dx * sin + dy * cos;

                    // Sample position in mask pixel space, mask centred at (halfW, halfH).
                    float sx = rx + halfW - 0.5f;
                    float sy = ry + halfH - 0.5f;

                    byte coverage = SampleBilinear(mask, sx, sy);
                    if (coverage == 0) continue;

                    byte a = (byte)((coverage * colorA + 127) / 255);
                    if (a == 0) continue;
                    target.BlendPixel(x, y, colorR, colorG, colorB, a);
                }
            }
        }

        /// <summary>Bilinear sample of the mask's coverage at fractional (sx,sy); 0 outside the
        /// mask's own bounds (treated as fully transparent, not clamped/repeated - a glyph mask
        /// has no meaningful content beyond its own edge).</summary>
        private static byte SampleBilinear(GlyphMask mask, float sx, float sy)
        {
            int x0 = (int)Math.Floor(sx), y0 = (int)Math.Floor(sy);
            int x1 = x0 + 1, y1 = y0 + 1;
            float fx = sx - x0, fy = sy - y0;

            float c00 = SampleClamped(mask, x0, y0);
            float c10 = SampleClamped(mask, x1, y0);
            float c01 = SampleClamped(mask, x0, y1);
            float c11 = SampleClamped(mask, x1, y1);

            float top = c00 + (c10 - c00) * fx;
            float bottom = c01 + (c11 - c01) * fx;
            float v = top + (bottom - top) * fy;
            return (byte)Math.Max(0, Math.Min(255, (int)(v + 0.5f)));
        }

        private static byte SampleClamped(GlyphMask mask, int x, int y)
        {
            if ((uint)x >= (uint)mask.Width || (uint)y >= (uint)mask.Height) return 0;
            return mask.Coverage[y * mask.Width + x];
        }
    }
}
