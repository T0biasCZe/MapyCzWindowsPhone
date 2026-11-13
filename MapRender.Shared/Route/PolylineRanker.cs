using System;
using System.Collections.Generic;

namespace MapRender.Route
{
    /// <summary>Ramer-Douglas-Peucker IMPORTANCE ranking for a route polyline - ranks every vertex
    /// once by the RDP error at which it first becomes necessary, so a redraw at any zoom is a
    /// single O(n) filter pass instead of re-running RDP. Provably equivalent to actually re-running
    /// RDP per zoom (0 vertices differ at z8/10/12/14/16/18 against a real 377 km / 4878-point
    /// route - see br4-research/PHONE-ROUTE-PLANNING-FORMAT.md and Br4Decoder's "routeranktest"),
    /// PROVIDED the monotone-parent clamp below is kept - without it the two diverge.</summary>
    public static class PolylineRanker
    {
        /// <summary>Above this point count, RDP's O(n^2) worst case becomes a real freeze risk on
        /// this platform (a 4878-point real route is nowhere near it) - fall back to plain
        /// every-Nth decimation instead of ranking. A pathological/corrupt route should degrade,
        /// not lock the app.</summary>
        public const int MaxPointsForFullRank = 20000;

        /// <summary>Ranks every vertex by the (normalised, zoom-independent) RDP error at which it
        /// first becomes necessary to keep. Endpoints are always kept - ranked PositiveInfinity, so
        /// they pass any tolerance. Iterative with an explicit stack (a 4878-point recursion is a
        /// stack-overflow risk on this platform, and RDP's recursion depth is data-dependent).</summary>
        public static double[] Rank(IList<GeoPoint> pts)
        {
            int n = pts.Count;
            var importance = new double[n];
            if (n == 0) return importance;
            importance[0] = double.PositiveInfinity;
            importance[n - 1] = double.PositiveInfinity;
            if (n <= 2) return importance;

            if (n > MaxPointsForFullRank)
            {
                // Fallback: rank by position only (every point gets a distinct, evenly-spaced
                // importance so FilterInto can still take an even every-Nth subset via tolerance).
                // Not RDP-equivalent, but bounded O(n) and never freezes.
                for (int i = 1; i < n - 1; i++)
                    importance[i] = (double)i / n;
                return importance;
            }

            // Precompute normalised web-mercator coordinates once - seg-distance runs in this
            // space so importance is zoom-independent (see Rank's own doc comment).
            var merc = new GeoPoint[n];
            for (int i = 0; i < n; i++) merc[i] = ToNormalisedMercator(pts[i]);

            var stack = new Stack<Segment>();
            stack.Push(new Segment(0, n - 1, double.PositiveInfinity));

            while (stack.Count > 0)
            {
                Segment seg = stack.Pop();
                if (seg.End <= seg.Start + 1) continue;

                double best = -1.0;
                int bestIndex = -1;
                GeoPoint a = merc[seg.Start], b = merc[seg.End];
                for (int k = seg.Start + 1; k < seg.End; k++)
                {
                    double d = PointSegmentDistance(merc[k], a, b);
                    if (d > best) { best = d; bestIndex = k; }
                }
                if (bestIndex < 0) continue;

                // Monotone clamp - never exceed the parent split's own error. This is what makes
                // filtering by threshold EXACTLY equivalent to re-running RDP with that threshold;
                // without it a child split could report a larger error than the split that
                // produced it, which real RDP (which only ever recurses into an already-kept
                // interval) can never do.
                double v = Math.Min(best, seg.ParentImportance);
                importance[bestIndex] = v;
                stack.Push(new Segment(seg.Start, bestIndex, v));
                stack.Push(new Segment(bestIndex, seg.End, v));
            }

            return importance;
        }

        /// <summary>Writes the subset of pts whose importance exceeds toleranceNormalised into
        /// `into` (caller-owned, so a per-frame redraw doesn't allocate), preserving original
        /// order. Returns the count written. Caller does the viewport cull FIRST and importance
        /// filter SECOND (see RouteModule) - reversing that order is still correct but wastes work
        /// scanning off-screen points.</summary>
        public static int FilterInto(IList<GeoPoint> pts, double[] importance, double toleranceNormalised, IList<GeoPoint> into)
        {
            into.Clear();
            int count = 0;
            int n = Math.Min(pts.Count, importance.Length);
            for (int i = 0; i < n; i++)
            {
                if (importance[i] > toleranceNormalised)
                {
                    into.Add(pts[i]);
                    count++;
                }
            }
            return count;
        }

        /// <summary>Normalised-mercator tolerance corresponding to `pixels` screen pixels at the
        /// given zoom - same expression as Rank's own coordinate space, so the two never disagree.
        /// tileSize is the same base tile size (256, or 384/512 at this app's 1.5x/2x render scale)
        /// used everywhere else map-side.</summary>
        public static double ToleranceFor(int zoom, double tileSize, double pixels)
        {
            double scale = tileSize * Math.Pow(2, zoom);
            return pixels / scale;
        }

        private static GeoPoint ToNormalisedMercator(GeoPoint p)
        {
            double x = (p.Lon + 180.0) / 360.0;
            double sinLat = Math.Sin(p.Lat * Math.PI / 180.0);
            // Clamp - a route point exactly at +/-90 (never happens in practice) would otherwise
            // feed log(0) below.
            sinLat = Math.Max(-0.9999, Math.Min(0.9999, sinLat));
            double y = 0.5 - Math.Log((1 + sinLat) / (1 - sinLat)) / (4 * Math.PI);
            return new GeoPoint(x, y);
        }

        private static double PointSegmentDistance(GeoPoint p, GeoPoint a, GeoPoint b)
        {
            double dx = b.Lon - a.Lon, dy = b.Lat - a.Lat;
            if (dx == 0 && dy == 0) return Math.Sqrt((p.Lon - a.Lon) * (p.Lon - a.Lon) + (p.Lat - a.Lat) * (p.Lat - a.Lat));
            double t = ((p.Lon - a.Lon) * dx + (p.Lat - a.Lat) * dy) / (dx * dx + dy * dy);
            t = Math.Max(0.0, Math.Min(1.0, t));
            double cx = a.Lon + t * dx, cy = a.Lat + t * dy;
            return Math.Sqrt((p.Lon - cx) * (p.Lon - cx) + (p.Lat - cy) * (p.Lat - cy));
        }

        private struct Segment
        {
            public readonly int Start, End;
            public readonly double ParentImportance;
            public Segment(int start, int end, double parentImportance) { Start = start; End = end; ParentImportance = parentImportance; }
        }
    }
}
