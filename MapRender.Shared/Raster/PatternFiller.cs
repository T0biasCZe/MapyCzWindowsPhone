using System;

namespace MapRender.Raster
{
    /// <summary>
    /// Fills a polygon with a tiled sprite instead of a flat colour (PolygonPatternSymbolizer
    /// - marsh hatching, bare-rock texture, ...). Shares ScanlineRasterizer's exact-coverage
    /// scanline core (RasterizeRows) so the polygon edge itself gets the same anti-aliasing a
    /// solid fill would; only the per-pixel colour source differs.
    /// </summary>
    public static class PatternFiller
    {
        /// <param name="tileWidth">The repeat period in buffer pixels, X axis -
        /// PolygonPatternSymbolizer's own Width. The sprite's native pixel size is scaled to
        /// fit this period (nearest-neighbor), so a sprite whose native size already matches
        /// needs no scaling at all. Tiling is aligned to the BUFFER's own pixel grid (x=0,
        /// y=0), not rotated/offset per polygon - matches how a background texture is expected
        /// to look continuous across adjacent polygons of the same kind.</param>
        /// <param name="tileHeight">The repeat period in buffer pixels, Y axis.</param>
        public static void Fill(PathBuilder path, FillRule rule, SpriteImage pattern, float tileWidth, float tileHeight, PixelBuffer target)
        {
            if (pattern == null || tileWidth <= 0f || tileHeight <= 0f) return;

            ScanlineRasterizer.RasterizeRows(path, rule, target, (x, y, cov) =>
            {
                float u = Mod(x, tileWidth) / tileWidth;
                float v = Mod(y, tileHeight) / tileHeight;
                int sx = Math.Min(pattern.Width - 1, (int)(u * pattern.Width));
                int sy = Math.Min(pattern.Height - 1, (int)(v * pattern.Height));

                int px = pattern.Pixels[sy * pattern.Width + sx];
                byte srcA = (byte)(px >> 24);
                if (srcA == 0) return;
                byte a = (byte)(srcA * cov + 0.5f);
                if (a > 0) target.BlendPixel(x, y, (byte)(px >> 16), (byte)(px >> 8), (byte)px, a);
            });
        }

        /// <summary>Positive-result modulo (x % m can be negative in C# for negative x, which
        /// would break the tile-index computation right at/near the buffer's own origin).</summary>
        private static float Mod(float x, float m)
        {
            float r = x % m;
            return r < 0 ? r + m : r;
        }
    }
}
