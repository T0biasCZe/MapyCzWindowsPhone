namespace MapRender.Text
{
    /// <summary>
    /// One rasterized glyph, ALPHA ONLY - see PHONE-TEXT-RASTER-PLAN.md's Stage 1: colour is
    /// applied by the blitter at draw time (MaskBlitter), never baked in here, so the atlas key
    /// space stays (face, size, char) regardless of how many fill/halo colours end up using it.
    /// </summary>
    public sealed class GlyphMask
    {
        /// <summary>Width*Height bytes, row-major, 0..255 coverage. Empty for a glyph with no
        /// ink (space, or a codepoint the font has no outline for) - Width/Height are 0 in that
        /// case too, and callers should treat it as "nothing to blit", not an error.</summary>
        public readonly byte[] Coverage;
        public readonly int Width;
        public readonly int Height;

        /// <summary>Offset from the glyph's pen origin (baseline, X at the glyph's left edge)
        /// to this mask's top-left pixel - same convention font rasterizers universally use
        /// (positive BearingY is UP from the baseline, so the mask is drawn at
        /// penY - BearingY).</summary>
        public readonly float BearingX;
        public readonly float BearingY;

        /// <summary>How far the pen advances for this glyph at the size it was rasterized at -
        /// NOT used for layout on this project (LabelModule keeps its own kerned-pair
        /// MeasureAdvance/MeasureChar caches, ported from the desktop engine and confirmed
        /// against real data), but kept here since a rasterizer computes it "for free" and a
        /// future caller may prefer the font's own value over the desktop-derived heuristic.</summary>
        public readonly float Advance;

        public GlyphMask(byte[] coverage, int width, int height, float bearingX, float bearingY, float advance)
        {
            Coverage = coverage;
            Width = width;
            Height = height;
            BearingX = bearingX;
            BearingY = bearingY;
            Advance = advance;
        }

        /// <summary>Shared no-ink instance - spaces and "rasterizer had nothing to draw" both
        /// resolve to this rather than a fresh zero-length allocation each time.</summary>
        public static readonly GlyphMask Empty = new GlyphMask(new byte[0], 0, 0, 0, 0, 0);
    }
}
