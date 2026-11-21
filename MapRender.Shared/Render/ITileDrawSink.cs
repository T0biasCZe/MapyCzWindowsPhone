using System.Collections.Generic;
using MapRender.Raster;

namespace MapRender.Render
{
    /// <summary>
    /// Draw-primitive seam between TileRenderer's feature-walking/label-collection logic and
    /// the backend that actually paints pixels - Stage 1 of PHONE-GPU-RENDERER-PLAN.md. Two
    /// implementations: PixelBufferSink (CPU, today's exact behaviour, moved behind this
    /// interface rather than rewritten) and, from Stage 2 onward, a Direct2D-backed sink.
    ///
    /// Scope is deliberately narrow: only the two operations the real-device perf log
    /// (l1020perflog4.txt) identifies as the actual cost - Tile/Raster/Fill (~8.4s) and
    /// Tile/Raster/Stroke (~32s, ~60% of total tile time) - go through here.
    /// StrokePolyline takes the raw polyline + stroke parameters, NOT a pre-stroked path -
    /// this is the whole point: Stroker is the dominant real cost, and a sink that only
    /// accepted already-stroked geometry would leave that cost on the CPU no matter which
    /// sink is active. Pattern fill (Tile/Raster/Pattern), raster-background blit
    /// (Tile/Raster/Background), and line-marker sprite placement (Tile/Raster/Sprite) are
    /// each a small fraction of tile time by comparison and still reach the pixel buffer
    /// directly via the <see cref="Buffer"/> escape hatch for now - narrowing this seam to
    /// what the GPU conversion is actually motivated by, not a blanket everything-through-an-
    /// interface rewrite. Revisit if/when those become worth moving too.
    ///
    /// Dashing: StrokePolyline takes the raw dash-array (pixel on/off run lengths, index 0 =
    /// on - the SVG/mapnik convention this style file follows, see Dasher's own doc comment)
    /// rather than a pre-dashed set of sub-polylines. This is Stage 2's own fix, not part of
    /// the original Stage 1 seam: Stage 1 had TileRenderer call Dasher.Dash itself and hand
    /// the sink one already-cut sub-polyline per dash segment, which meant a GPU sink had to
    /// build and draw one PathGeometry PER DASH (hundreds per line on a typical dashed road) -
    /// exactly the kind of per-primitive COM overhead this stage's own perf log showed costing
    /// real time. Direct2D dashes natively (StrokeStyleProperties.DashStyle=Custom + a dashes
    /// array in units of stroke width - see D2DResourceCache.GetStrokeStyle), so passing the
    /// raw array through lets the GPU sink build ONE geometry and ONE DrawGeometry call per
    /// line regardless of how many dashes it contains. The CPU sink still calls Dasher.Dash
    /// internally (see PixelBufferSink) - this only changes WHERE the dashing happens, not
    /// whether it does, so CPU output is unchanged (and is in fact now closer to the original
    /// pre-Stage-1 code than Stage 1 itself was - back to one accumulated path + one Fill call
    /// per line, not one Fill call per dash segment).
    /// </summary>
    public interface ITileDrawSink
    {
        /// <summary>Fills an already-built path (polygon rings, building shadow/fill, circle
        /// fill/outline) with a flat colour at the given opacity.</summary>
        void FillPath(PathBuilder path, FillRule rule, uint color, float opacity);

        /// <summary>Strokes one polyline (already transformed into buffer pixel space) with
        /// the given width/cap/join/offset/dash-array and fills the result with a flat colour.
        /// <paramref name="dashArray"/> is null or empty for a solid line - see the interface
        /// doc comment for units and why this takes the raw array rather than a pre-dashed
        /// polyline.</summary>
        void StrokePolyline(List<Vec2> points, float strokeWidth, bool roundCap, bool roundJoin, float offset, uint color, float opacity, float[] dashArray);

        /// <summary>Strokes many polylines that share every stroke parameter (one symbolizer in one data tile); <paramref name="offsets"/>[i] is the
        /// sideways offset of <paramref name="lines"/>[i]. Equivalent to calling <see cref="StrokePolyline"/> for each in order - a sink may merge them
        /// into one draw when that cannot change the result (a GPU sink: one geometry with many figures instead of one geometry per line).</summary>
        void StrokePolylines(List<List<Vec2>> lines, List<float> offsets, float strokeWidth, bool roundCap, bool roundJoin, uint color, float opacity, float[] dashArray);

        /// <summary>Raw pixel-buffer escape hatch for the draw paths not yet routed through a
        /// primitive above - see interface doc comment for which ones and why. A future
        /// GPU-backed sink either keeps a CPU-side PixelBuffer around for these (composited in
        /// afterward) or, once none of the real style data exercises them on a GPU-eligible
        /// path, can retire this member entirely. A GPU sink (Stage 2's D2DTileSink) must keep
        /// whichever side (GPU target or this CPU buffer) is currently stale synced with the
        /// other BEFORE returning it here and BEFORE the next FillPath/StrokePolyline call, so
        /// draw order stays correct across backend switches within one tile - see
        /// D2DTileSink's own doc comment for how.</summary>
        PixelBuffer Buffer { get; }

        /// <summary>Finalizes this tile's render and returns the cropped outputSize x
        /// outputSize premultiplied-ARGB result (Margin already stripped) - replaces a plain
        /// `buffer.CropCenter(...)` call now that the authoritative pixels might live on a GPU
        /// target rather than always in a CPU PixelBuffer. Called exactly once, after every
        /// draw call for this tile has already happened.</summary>
        int[] Finish(int outputSize);
    }
}
