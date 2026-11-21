using System.Collections.Generic;
using MapRender.Raster;
using SharpDX.Direct2D1;
using SharpDX.Mathematics.Interop;

namespace MapRender.D3D.Tiles
{
    /// <summary>
    /// Converts this codebase's own geometry representations (PathBuilder's contours, a raw
    /// polyline) into ID2D1PathGeometry - PHONE-GPU-RENDERER-PLAN.md Stage 2. Kept separate
    /// from D2DTileSink so the SharpDX-Direct2D1-specific geometry-building code has a single,
    /// narrow home, mirroring D2DTileSpike.cs's AddClosedFigure/AddOpenFigure (Stage 0's spike)
    /// but promoted to real, reusable production code.
    /// </summary>
    internal static class D2DGeometryFactory
    {
        /// <summary>Builds ONE PathGeometry holding every contour in <paramref name="path"/> as
        /// a closed figure, with the fill mode mapped from <paramref name="rule"/> - matches
        /// ScanlineRasterizer.Fill's semantics exactly (all contours of one PathBuilder are one
        /// logical shape sharing one fill rule; see PathBuilder's own doc comment on why
        /// Stroker emits many small overlapping contours that only look right unioned together
        /// under NonZero).</summary>
        public static PathGeometry BuildFillGeometry(Factory1 factory, PathBuilder path, FillRule rule)
        {
            var geom = new PathGeometry(factory);
            using (var sink = geom.Open())
            {
                foreach (var contour in path.Contours)
                {
                    if (contour.Count < 3) continue; // PathBuilder.AddContour already enforces this, defensive here too
                    AddClosedFigure(sink, contour);
                }
                sink.SetFillMode(rule == FillRule.EvenOdd ? FillMode.Alternate : FillMode.Winding);
                sink.Close();
            }
            return geom;
        }

        /// <summary>Builds a PathGeometry for one open polyline - the shape DrawGeometry strokes
        /// natively on the GPU (see ITileDrawSink.StrokePolyline's doc comment for why this
        /// takes raw points, not a pre-stroked path).</summary>
        public static PathGeometry BuildStrokeGeometry(Factory1 factory, List<Vec2> points)
        {
            var geom = new PathGeometry(factory);
            using (var sink = geom.Open())
            {
                AddOpenFigure(sink, points);
                sink.Close();
            }
            return geom;
        }

        /// <summary>ONE PathGeometry with every polyline of <paramref name="lines"/>[from..to) as its own open figure - one stroke draw for the lot.
        /// Each figure keeps its own caps, joins and dash phase, exactly as if drawn alone.</summary>
        public static PathGeometry BuildStrokeGeometry(Factory1 factory, List<List<Vec2>> lines, int from, int to)
        {
            var geom = new PathGeometry(factory);
            using (var sink = geom.Open())
            {
                for (int i = from; i < to; i++)
                    if (lines[i].Count >= 2) AddOpenFigure(sink, lines[i]);
                sink.Close();
            }
            return geom;
        }

        /// <summary>One AddLines COM call for the whole contour tail, not one AddLine call per
        /// vertex - real tiles push 500-1400+ geometries each with several vertices, and the
        /// per-vertex version was measured as a real, uninstrumented cost (Tile/Raster/Fill and
        /// /Stroke minus Gpu/FillCall and Gpu/StrokeCall - the gap between "the CPU-side entry
        /// loop's total time" and "the GPU draw call's own time" - showed ~5.8s unaccounted for
        /// across one 56-tile load, and this per-point marshaling was the leading suspect).</summary>
        private static void AddClosedFigure(GeometrySink sink, List<Vec2> contour)
        {
            sink.BeginFigure(new RawVector2(contour[0].X, contour[0].Y), FigureBegin.Filled);
            if (contour.Count > 1) sink.AddLines(ToRawVectors(contour, 1));
            sink.EndFigure(FigureEnd.Closed);
        }

        private static void AddOpenFigure(GeometrySink sink, List<Vec2> points)
        {
            sink.BeginFigure(new RawVector2(points[0].X, points[0].Y), FigureBegin.Hollow);
            if (points.Count > 1) sink.AddLines(ToRawVectors(points, 1));
            sink.EndFigure(FigureEnd.Open);
        }

        /// <summary>points[startIndex..] as a RawVector2[] - BeginFigure already consumed
        /// index 0, so AddLines only needs the tail.</summary>
        private static RawVector2[] ToRawVectors(List<Vec2> points, int startIndex)
        {
            var result = new RawVector2[points.Count - startIndex];
            for (int i = 0; i < result.Length; i++)
            {
                var p = points[startIndex + i];
                result[i] = new RawVector2(p.X, p.Y);
            }
            return result;
        }
    }
}
