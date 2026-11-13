using System;
using System.Collections.Generic;

namespace MapRender.Raster
{
    /// <summary>
    /// Converts one polyline into a set of small convex contours (segment quads, join
    /// wedges/fans, end-cap fans) appended to a PathBuilder - NOT a single merged silhouette
    /// polygon. Deliberately: ScanlineRasterizer.Fill's non-zero winding rule unions
    /// overlapping convex pieces for free, so there is no offset-curve/polygon-boolean math
    /// anywhere in here. Always fill Stroker's output with FillRule.NonZero - the pieces are
    /// only guaranteed to union correctly under that rule, not EvenOdd (overlapping pieces
    /// would cancel out under EvenOdd).
    /// </summary>
    public static class Stroker
    {
        private const float MiterLimit = 4f;
        private const int JoinSegments = 12;
        private const int CapSegments = 10;

        /// <param name="points">The polyline, already in buffer-pixel space.</param>
        /// <param name="width">Full stroke width in px (half-width is used internally).</param>
        /// <param name="roundCap">Round end caps if true, else butt (no cap geometry at all).</param>
        /// <param name="roundJoin">Round interior joins if true, else miter-with-bevel-fallback.</param>
        /// <param name="offset">Parallel offset in px, applied before stroking - positive
        /// shifts "left" of the line's own direction (screen space, matching Vec2.PerpCcw).</param>
        public static void Stroke(IReadOnlyList<Vec2> points, float width, bool roundCap, bool roundJoin, float offset, PathBuilder output)
        {
            if (points.Count < 2 || width <= 0f) return;

            var pts = offset == 0f ? points : ApplyOffset(points, offset);
            float hw = width / 2f;

            // Per-segment direction, precomputed once (skip/flag degenerate zero-length
            // segments so joins on either side of one don't divide by zero).
            int n = pts.Count;
            var dirs = new Vec2[n - 1];
            var valid = new bool[n - 1];
            for (int i = 0; i < n - 1; i++)
            {
                Vec2 d = pts[i + 1] - pts[i];
                float len = d.Length();
                valid[i] = len >= 1e-4f;
                dirs[i] = valid[i] ? new Vec2(d.X / len, d.Y / len) : new Vec2(0, 0);
            }

            for (int i = 0; i < n - 1; i++)
            {
                if (!valid[i]) continue;
                Vec2 nrm = dirs[i].PerpCcw() * hw;
                output.AddQuad(pts[i] + nrm, pts[i + 1] + nrm, pts[i + 1] - nrm, pts[i] - nrm);
            }

            for (int i = 1; i < n - 1; i++)
            {
                if (!valid[i - 1] || !valid[i]) continue;
                if (roundJoin)
                    EmitDisc(output, pts[i], hw, JoinSegments);
                else
                    EmitMiterOrBevelJoin(output, pts[i], dirs[i - 1], dirs[i], hw);
            }

            if (roundCap)
            {
                int first = FirstValid(valid);
                int last = LastValid(valid);
                if (first >= 0) EmitCap(output, pts[first], dirs[first], hw, atStart: true);
                if (last >= 0) EmitCap(output, pts[last + 1], dirs[last], hw, atStart: false);
            }
        }

        private static int FirstValid(bool[] valid)
        {
            for (int i = 0; i < valid.Length; i++) if (valid[i]) return i;
            return -1;
        }

        private static int LastValid(bool[] valid)
        {
            for (int i = valid.Length - 1; i >= 0; i--) if (valid[i]) return i;
            return -1;
        }

        /// <summary>Shifts each vertex along the (normalized) average of its adjacent
        /// segments' left-normals, scaled by offset. Endpoints use their single adjacent
        /// segment's normal. Public (not just used internally by Stroke) so a GPU sink can
        /// reuse this exact cheap O(n) geometry-prep step before handing points to native GPU
        /// stroking (PHONE-GPU-RENDERER-PLAN.md Stage 2's D2DTileSink) rather than
        /// reimplementing perpendicular-offset math a second time - only the expensive part
        /// (the actual stroke-to-fill expansion below) is what Stage 2 moves off the CPU.</summary>
        public static List<Vec2> ApplyOffset(IReadOnlyList<Vec2> points, float offset)
        {
            int n = points.Count;
            var result = new List<Vec2>(n);
            var normals = new Vec2[n - 1];
            for (int i = 0; i < n - 1; i++)
            {
                Vec2 d = (points[i + 1] - points[i]).Normalized();
                normals[i] = d.PerpCcw();
            }
            for (int i = 0; i < n; i++)
            {
                Vec2 nrm;
                if (i == 0) nrm = normals[0];
                else if (i == n - 1) nrm = normals[n - 2];
                else nrm = (normals[i - 1] + normals[i]).Normalized();
                result.Add(points[i] + nrm * offset);
            }
            return result;
        }

        private static void EmitDisc(PathBuilder output, Vec2 center, float radius, int segments)
        {
            var contour = new List<Vec2>(segments);
            for (int i = 0; i < segments; i++)
            {
                double t = 2 * Math.PI * i / segments;
                contour.Add(new Vec2(center.X + radius * (float)Math.Cos(t), center.Y + radius * (float)Math.Sin(t)));
            }
            AddWithConsistentWinding(output, contour);
        }

        /// <summary>Semicircular cap bulging away from the polyline body. Derivation: for a
        /// left-normal n = PerpCcw(dir), sweeping the arc counter-clockwise (increasing angle)
        /// from n by 180 degrees passes through -dir at the midpoint; sweeping clockwise passes
        /// through +dir. The start cap must bulge in -dir0 (away from the line, since dir0
        /// points INTO the polyline from the start) -> sweep CCW. The end cap must bulge in
        /// +dirLast (continuing past the line's actual end) -> sweep CW.</summary>
        private static void EmitCap(PathBuilder output, Vec2 point, Vec2 segmentDir, float hw, bool atStart)
        {
            Vec2 n = segmentDir.PerpCcw();
            double baseAngle = Math.Atan2(n.Y, n.X);
            double sweep = atStart ? Math.PI : -Math.PI;

            var contour = new List<Vec2>(CapSegments + 1) { point };
            for (int i = 0; i <= CapSegments; i++)
            {
                double t = baseAngle + sweep * i / CapSegments;
                contour.Add(new Vec2(point.X + hw * (float)Math.Cos(t), point.Y + hw * (float)Math.Sin(t)));
            }
            AddWithConsistentWinding(output, contour);
        }

        /// <summary>Emits join geometry on BOTH sides of the turn (not just the outer side) -
        /// the inner side's pieces just redundantly overlap the already-touching segment
        /// quads there, which non-zero winding absorbs for free; determining which side is
        /// actually outer isn't worth the extra code for that.</summary>
        private static void EmitMiterOrBevelJoin(PathBuilder output, Vec2 p1, Vec2 dir0, Vec2 dir1, float hw)
        {
            Vec2 n0 = dir0.PerpCcw() * hw;
            Vec2 n1 = dir1.PerpCcw() * hw;

            EmitJoinSide(output, p1, p1 + n0, dir0, p1 + n1, dir1, hw);
            EmitJoinSide(output, p1, p1 - n0, dir0, p1 - n1, dir1, hw);
        }

        private static void EmitJoinSide(PathBuilder output, Vec2 p1, Vec2 edge0Point, Vec2 dir0, Vec2 edge1Point, Vec2 dir1, float hw)
        {
            if (TryIntersectLines(edge0Point, dir0, edge1Point, dir1, out Vec2 apex))
            {
                float miterLen = (apex - p1).Length();
                if (miterLen <= hw * MiterLimit)
                {
                    AddWithConsistentWinding(output, new List<Vec2> { edge0Point, apex, p1 });
                    AddWithConsistentWinding(output, new List<Vec2> { apex, edge1Point, p1 });
                    return;
                }
            }
            // Parallel segments (no intersection) or miter limit exceeded: bevel.
            AddWithConsistentWinding(output, new List<Vec2> { p1, edge0Point, edge1Point });
        }

        /// <summary>Every AddQuad segment-quad piece (see Stroke, above) has the SAME signed
        /// area sign no matter which way the segment points - a direct consequence of
        /// nrm = dir.PerpCcw()*hw always being defined relative to dir, never in absolute
        /// (x,y) terms. Every OTHER contour Stroker emits (round-join discs, end caps, miter/
        /// bevel join triangles) was originally built with a fixed/independent point order
        /// that did NOT reliably match that sign - confirmed by direct shoelace calculation:
        /// segment quads always come out negative, EmitDisc's absolute-CCW circle parametrization
        /// always came out positive (the opposite sign), and EmitCap/EmitJoinSide's sign
        /// depended on which case was hit. Under ScanlineRasterizer's NonZero fill rule that's
        /// a real bug, not cosmetic: overlapping same-signed contours ADD (still filled,
        /// nonzero != 0), but overlapping OPPOSITE-signed contours CANCEL to a winding of
        /// exactly 0 wherever they overlap - a hole punched through, back to the background
        /// colour, at every round join along a stroked line. This is what the background-
        /// coloured circular gaps in rendered roads/rivers actually were.
        ///
        /// Fix: force every contour Stroker emits to the SAME sign as the quads (computed
        /// once, empirically, as negative) by reversing its point order whenever the signed
        /// area comes out the wrong way - correctness no longer depends on getting each
        /// case's chirality right by hand.</summary>
        private static void AddWithConsistentWinding(PathBuilder output, List<Vec2> contour)
        {
            if (SignedArea(contour) > 0f) contour.Reverse();
            output.AddContour(contour);
        }

        private static float SignedArea(List<Vec2> pts)
        {
            float sum = 0f;
            int n = pts.Count;
            for (int i = 0; i < n; i++)
            {
                Vec2 a = pts[i];
                Vec2 b = pts[(i + 1) % n];
                sum += a.X * b.Y - b.X * a.Y;
            }
            return sum;
        }

        /// <summary>Standard 2D line-line intersection: A + t*dA meets B + s*dB. Returns false
        /// for (near-)parallel lines.</summary>
        private static bool TryIntersectLines(Vec2 a, Vec2 dirA, Vec2 b, Vec2 dirB, out Vec2 result)
        {
            float denom = dirA.X * dirB.Y - dirA.Y * dirB.X;
            if (Math.Abs(denom) < 1e-6f) { result = default; return false; }
            float t = ((b.X - a.X) * dirB.Y - (b.Y - a.Y) * dirB.X) / denom;
            result = a + dirA * t;
            return true;
        }
    }
}
