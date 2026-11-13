namespace MapRender.Text
{
    /// <summary>
    /// Portable seam over a real font-rasterization engine - see PHONE-TEXT-RASTER-PLAN.md's
    /// Stage 1. `MapRender.Shared` stays platform-free (per PHONE-APP-PLAN.md's rule), so this
    /// interface is all it knows; the phone implementation
    /// (`MapyCzWpClientRT/Platform/DirectWriteGlyphRasterizer.cs`) is DirectWrite-backed and
    /// lives under Platform/ like every other platform type.
    /// </summary>
    public interface IGlyphRasterizer
    {
        /// <summary>Rasterizes one character at one (face, size). Never returns null - a glyph
        /// with no ink (space, unmapped codepoint) returns <see cref="GlyphMask.Empty"/>, and an
        /// unresolvable face name returns whatever fallback face the implementation documents,
        /// not an exception - a missing/substituted font should degrade the label, not the
        /// whole rebuild.</summary>
        GlyphMask Rasterize(string faceName, float size, char ch);

        /// <summary>Kerned-pair advance width (prev, ch) at (face, size) - same "measure the
        /// pair, not the lone glyph" technique LabelModule's own MeasureAdvance already uses for
        /// the XAML path, exposed here so the rasterized path can eventually share one source of
        /// truth instead of carrying two independent measurement systems.</summary>
        float MeasureAdvance(string faceName, float size, char prev, char ch);
    }
}
