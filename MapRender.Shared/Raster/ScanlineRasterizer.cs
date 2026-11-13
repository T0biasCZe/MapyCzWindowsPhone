using System;
using System.Collections.Generic;

namespace MapRender.Raster
{
    public enum FillRule { NonZero, EvenOdd }

    /// <summary>
    /// Anti-aliased polygon fill: 4 vertical sub-scanlines per output row, each with exact
    /// (not just binary in/out) horizontal coverage per pixel. Deterministic, no
    /// floating-point cell/area bookkeeping the way a true analytic rasterizer (FreeType-style)
    /// needs - a coverage array accumulated in plain floats instead of the plan's originally-
    /// sketched fixed-point ushort[], for simplicity; still exact per sub-scanline and more
    /// than precise enough at these tile sizes. See BR4-FORMAT-SPEC.md / the renderer plan,
    /// Phase 2.
    /// </summary>
    public static class ScanlineRasterizer
    {
        private const int SubSamples = 4;

        private struct Edge
        {
            public float X0, Y0, X1, Y1;
        }

        // Not a (float, int) ValueTuple - confirmed missing from the WP8.1 Silverlight
        // reference assemblies this file is compiled into via MapRender.Shared (CS8179 when
        // tested). A plain struct instead, same pattern as PoiZoomRange/DataBlockError.
        private struct Crossing
        {
            public float X;
            public int Winding;
        }

        /// <summary>Fills every contour in path (unioned per FillRule - see PathBuilder's
        /// remarks on why Stroker relies on this for its per-piece convex geometry) with a
        /// solid colour. colorArgb's alpha byte is a BASE alpha (usually 0xFF, since real
        /// symbolizer opacity is applied via the separate opacity multiplier) - matches how
        /// Symbolizer's Fill/Stroke/Color fields already come out of StyleReader.</summary>
        public static void Fill(PathBuilder path, FillRule rule, uint colorArgb, float opacity, PixelBuffer target)
        {
            byte r = (byte)(colorArgb >> 16), g = (byte)(colorArgb >> 8), b = (byte)colorArgb;
            float baseAlpha = ((colorArgb >> 24) & 0xFF) * opacity;
            if (baseAlpha <= 0f) return;
            if (baseAlpha > 255f) baseAlpha = 255f;

            RasterizeRows(path, rule, target, (x, y, cov) =>
            {
                byte a = (byte)(baseAlpha * cov + 0.5f);
                if (a > 0) target.BlendPixel(x, y, r, g, b, a);
            });
        }

        /// <summary>Shared coverage core for Fill and PatternFiller - walks every covered
        /// pixel exactly once (per-row coverage computed via the same 4-sub-scanline exact
        /// span accumulation) and calls onCoverage(x, y, coverage in [0,1]) for each, leaving
        /// the colour source (solid vs a tiled sprite sample) to the caller. A per-pixel
        /// delegate call has some overhead, but at these tile sizes it's negligible next to
        /// the win of not duplicating the whole edge/subsample loop for pattern fills.</summary>
        internal static void RasterizeRows(PathBuilder path, FillRule rule, PixelBuffer target, Action<int, int, float> onCoverage)
        {
            if (path.Contours.Count == 0) return;

            var edges = BuildEdges(path, out float minX, out float minY, out float maxX, out float maxY);
            if (edges.Count == 0) return;

            int y0 = Math.Max(0, (int)Math.Floor(minY));
            int y1 = Math.Min(target.Height - 1, (int)Math.Ceiling(maxY));
            int x0 = Math.Max(0, (int)Math.Floor(minX));
            int x1 = Math.Min(target.Width - 1, (int)Math.Ceiling(maxX));
            if (y1 < y0 || x1 < x0) return;

            int rowWidth = x1 - x0 + 1;
            var coverage = new float[rowWidth];
            var crossings = new List<Crossing>();

            for (int py = y0; py <= y1; py++)
            {
                Array.Clear(coverage, 0, rowWidth);

                for (int s = 0; s < SubSamples; s++)
                {
                    float sy = py + (s + 0.5f) / SubSamples;
                    crossings.Clear();
                    foreach (var e in edges)
                    {
                        bool downward = e.Y1 > e.Y0;
                        float ylo = downward ? e.Y0 : e.Y1;
                        float yhi = downward ? e.Y1 : e.Y0;
                        if (sy < ylo || sy >= yhi) continue; // half-open: avoids double-counting shared vertices
                        float t = (sy - e.Y0) / (e.Y1 - e.Y0);
                        float ex = e.X0 + t * (e.X1 - e.X0);
                        crossings.Add(new Crossing { X = ex, Winding = downward ? 1 : -1 });
                    }
                    if (crossings.Count < 2) continue;
                    crossings.Sort((a, c) => a.X.CompareTo(c.X));

                    int winding = 0;
                    for (int i = 0; i < crossings.Count - 1; i++)
                    {
                        winding += crossings[i].Winding;
                        bool inside = rule == FillRule.NonZero ? winding != 0 : (winding & 1) != 0;
                        if (!inside) continue;
                        AccumulateSpan(coverage, x0, rowWidth, crossings[i].X, crossings[i + 1].X, 1f / SubSamples);
                    }
                }

                for (int i = 0; i < rowWidth; i++)
                {
                    float cov = coverage[i];
                    if (cov <= 0f) continue;
                    if (cov > 1f) cov = 1f;
                    onCoverage(x0 + i, py, cov);
                }
            }
        }

        /// <summary>Adds exact horizontal coverage (weighted by weight, typically 1/SubSamples)
        /// for the span [spanX0, spanX1) into the row-local coverage array (index 0 == pixel
        /// column x0).</summary>
        private static void AccumulateSpan(float[] coverage, int x0, int rowWidth, float spanX0, float spanX1, float weight)
        {
            if (spanX1 <= spanX0) return;
            int lo = (int)Math.Floor(spanX0);
            int hi = (int)Math.Floor(spanX1);
            // Clip the span to the row's own pixel range up front.
            if (hi < x0 || lo >= x0 + rowWidth) return;

            if (lo == hi)
            {
                int idx = lo - x0;
                if ((uint)idx < (uint)rowWidth) coverage[idx] += (spanX1 - spanX0) * weight;
                return;
            }
            // Partial first pixel.
            {
                int idx = lo - x0;
                if ((uint)idx < (uint)rowWidth) coverage[idx] += (lo + 1 - spanX0) * weight;
            }
            // Fully-covered pixels in between.
            for (int px = lo + 1; px < hi; px++)
            {
                int idx = px - x0;
                if ((uint)idx < (uint)rowWidth) coverage[idx] += weight;
            }
            // Partial last pixel.
            {
                int idx = hi - x0;
                if ((uint)idx < (uint)rowWidth) coverage[idx] += (spanX1 - hi) * weight;
            }
        }

        private static List<Edge> BuildEdges(PathBuilder path, out float minX, out float minY, out float maxX, out float maxY)
        {
            var edges = new List<Edge>();
            minX = minY = float.MaxValue;
            maxX = maxY = float.MinValue;

            foreach (var contour in path.Contours)
            {
                int n = contour.Count;
                if (n < 3) continue;
                for (int i = 0; i < n; i++)
                {
                    Vec2 a = contour[i];
                    Vec2 b = contour[(i + 1) % n];
                    if (a.Y != b.Y) edges.Add(new Edge { X0 = a.X, Y0 = a.Y, X1 = b.X, Y1 = b.Y }); // horizontal edges contribute 0 crossings, skip
                    if (a.X < minX) minX = a.X;
                    if (a.X > maxX) maxX = a.X;
                    if (a.Y < minY) minY = a.Y;
                    if (a.Y > maxY) maxY = a.Y;
                }
            }
            return edges;
        }
    }
}
