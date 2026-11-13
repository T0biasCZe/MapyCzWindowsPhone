using System.Collections.Generic;

namespace MapRender.Raster
{
    /// <summary>
    /// A set of contours (implicitly-closed point loops) in buffer-pixel space, ready for
    /// ScanlineRasterizer.Fill. Multiple contours may overlap freely - that's the whole point
    /// for Stroker's output (see Stroker.cs): each segment quad/join wedge/cap fan is its own
    /// small convex contour, and non-zero winding unions them all correctly with no polygon
    /// boolean math needed.
    /// </summary>
    public sealed class PathBuilder
    {
        public readonly List<List<Vec2>> Contours = new List<List<Vec2>>();

        /// <summary>Adds a contour as-is. The last point is implicitly connected back to the
        /// first by the rasterizer - do not repeat the first point at the end.</summary>
        public void AddContour(List<Vec2> points)
        {
            if (points.Count >= 3) Contours.Add(points);
        }

        /// <summary>Convenience for the common 3/4-point convex pieces Stroker emits.</summary>
        public void AddQuad(Vec2 a, Vec2 b, Vec2 c, Vec2 d) => Contours.Add(new List<Vec2> { a, b, c, d });

        public void AddTriangle(Vec2 a, Vec2 b, Vec2 c) => Contours.Add(new List<Vec2> { a, b, c });

        public void AddCircle(Vec2 center, float radius, int segments = 20)
        {
            var contour = new List<Vec2>(segments);
            for (int i = 0; i < segments; i++)
            {
                double t = 2 * System.Math.PI * i / segments;
                contour.Add(new Vec2(center.X + radius * (float)System.Math.Cos(t), center.Y + radius * (float)System.Math.Sin(t)));
            }
            Contours.Add(contour);
        }

        public void Clear() => Contours.Clear();
    }
}
