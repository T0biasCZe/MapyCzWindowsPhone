using System;
using System.Collections.Generic;

namespace MapRender.Route
{
    /// <summary>Given a route's geometry and a live GPS fix: how far along the route the fix is,
    /// and therefore how much distance/time remain. PHONE-ROUTE-UI-PLAN.md's "New shared logic"
    /// section - portable so Br4Decoder can test it against a real captured route before it ever
    /// runs on-device (same discipline as MapyGeometryCodec/PolylineRanker).
    ///
    /// Cumulative distances are precomputed ONCE per route (ComputeCumulativeDistances), so each
    /// live fix is an O(n) scan for the nearest point, not a re-integration of the whole route -
    /// same rank-once/query-cheap discipline PolylineRanker already follows.
    ///
    /// Distance/time maths deliberately do NOT depend on anything platform-specific (no
    /// MapProjection - that lives in the phone project and isn't visible from here), so this
    /// duplicates a small flat-earth distance approximation rather than share one. That
    /// duplication is the same trade Br4Decoder's own routecodectest FlatEarthLength already
    /// makes, for the same reason.</summary>
    public static class RouteProgress
    {
        public struct Result
        {
            /// <summary>Metres of route remaining AHEAD of the fix's nearest point - always
            /// non-negative, 0 once the fix's nearest point is the route's own last vertex.</summary>
            public double DistanceRemainingMeters;

            /// <summary>totalTimeSeconds scaled by the remaining FRACTION of the route's own
            /// length - the response carries no per-segment timing, so this is the best available
            /// estimate, not a real per-leg speed model. Meaningless (0) for a zero-length route.</summary>
            public double TimeRemainingSeconds;

            /// <summary>Perpendicular distance in metres from the fix to the nearest point ON the
            /// route (not to the nearest VERTEX - the projection lands on a segment interior more
            /// often than not).</summary>
            public double DistanceFromRouteMeters;

            /// <summary>True when DistanceFromRouteMeters exceeds the caller's own threshold -
            /// deliberately just a flag, not a re-route decision; the caller decides what off-
            /// route means for its own UI.</summary>
            public bool OffRoute;

            /// <summary>Index of the route vertex immediately BEFORE the nearest point (the start
            /// of the segment the fix projected onto) - exposed for a caller that wants to know
            /// which stretch of the route the fix is near, not just the pure distance numbers.</summary>
            public int NearestSegmentIndex;

            /// <summary>How far along the segment at NearestSegmentIndex the projection landed,
            /// 0..1 (0 = exactly on that vertex, 1 = on the NEXT vertex). Together with
            /// NearestSegmentIndex this is the EXACT point on the route, which
            /// NearestSegmentIndex alone is not: route geometry is decimated, so snapping to the
            /// nearer vertex can be tens of metres off. RouteModule uses this to cut the drawn
            /// polyline into travelled/ahead halves exactly at the user's position.</summary>
            public double NearestSegmentFraction;

            /// <summary>The projected point itself - the point ON the route closest to the fix.
            /// Derived from NearestSegmentIndex/Fraction; returned so callers don't each
            /// re-interpolate it.</summary>
            public GeoPoint NearestPoint;

            /// <summary>Compass bearing in degrees (0 = north, 90 = east) of the route AHEAD of
            /// the fix, measured over BearingLookaheadMeters so it reflects where the route is
            /// actually going rather than the jitter of one decimated segment. NaN when there is
            /// no route ahead to measure (fewer than 2 points, or already at the destination) -
            /// callers must check, since 0 is a legitimate bearing (due north).</summary>
            public double BearingAheadDegrees;
        }

        /// <summary>How far ahead along the route the auto-rotate bearing is measured. One
        /// decimated segment can be a couple of metres long and point almost anywhere, so a raw
        /// point-to-next-point bearing makes the map twitch; averaging over a short lookahead is
        /// what makes "rotate to follow the path" stable. 30 m is roughly a city block's worth of
        /// road at walking scale.</summary>
        public const double BearingLookaheadMeters = 30.0;

        private const double MetersPerDegreeLat = 111320.0;

        /// <summary>Precompute once per route (on plan/alternative-switch), reused by every
        /// subsequent Compute call for that same geometry.</summary>
        public static double[] ComputeCumulativeDistances(IList<GeoPoint> geometry)
        {
            var cumulative = new double[geometry.Count];
            for (int i = 1; i < geometry.Count; i++)
                cumulative[i] = cumulative[i - 1] + MetersBetween(geometry[i - 1], geometry[i]);
            return cumulative;
        }

        /// <summary>Scans every segment once (O(n) - the geometry is already decimated to at most
        /// a few thousand points even for a 377 km route, so this is cheap per fix). Degrades to
        /// a Result with everything 0/false for a route with fewer than 2 points - a caller with
        /// no real route shouldn't crash on a stray fix.</summary>
        public static Result Compute(IList<GeoPoint> geometry, double[] cumulativeDistances,
            double totalTimeSeconds, double fixLat, double fixLon, double offRouteThresholdMeters)
        {
            var result = new Result();
            int n = geometry.Count;
            if (n < 2 || cumulativeDistances.Length != n) return result;

            double bestDistFromRoute = double.MaxValue;
            double bestDistAlong = 0;
            int bestSegmentIndex = 0;
            double bestFraction = 0;

            for (int i = 0; i < n - 1; i++)
            {
                double distAlong, distFromRoute, fraction;
                ProjectOntoSegment(geometry[i], geometry[i + 1], fixLat, fixLon, cumulativeDistances[i], cumulativeDistances[i + 1],
                    out distAlong, out distFromRoute, out fraction);

                if (distFromRoute < bestDistFromRoute)
                {
                    bestDistFromRoute = distFromRoute;
                    bestDistAlong = distAlong;
                    bestSegmentIndex = i;
                    bestFraction = fraction;
                }
            }

            double totalLength = cumulativeDistances[n - 1];
            double remaining = Math.Max(0, totalLength - bestDistAlong);
            double fractionRemaining = totalLength > 0 ? remaining / totalLength : 0;

            result.DistanceRemainingMeters = remaining;
            result.TimeRemainingSeconds = totalTimeSeconds * fractionRemaining;
            result.DistanceFromRouteMeters = bestDistFromRoute;
            result.OffRoute = bestDistFromRoute > offRouteThresholdMeters;
            result.NearestSegmentIndex = bestSegmentIndex;
            result.NearestSegmentFraction = bestFraction;
            result.NearestPoint = Interpolate(geometry[bestSegmentIndex], geometry[bestSegmentIndex + 1], bestFraction);
            result.BearingAheadDegrees = ComputeBearingAhead(geometry, cumulativeDistances, bestDistAlong);
            return result;
        }

        /// <summary>Bearing from the projected point to whatever point lies BearingLookaheadMeters
        /// further along the route (or the route's end, whichever comes first). NaN when the fix
        /// is already at/past the end, since there is then no "ahead" to point at.</summary>
        private static double ComputeBearingAhead(IList<GeoPoint> geometry, double[] cumulativeDistances, double distAlong)
        {
            int n = geometry.Count;
            double totalLength = cumulativeDistances[n - 1];
            if (distAlong >= totalLength) return double.NaN;

            GeoPoint from = PointAtDistance(geometry, cumulativeDistances, distAlong);
            GeoPoint to = PointAtDistance(geometry, cumulativeDistances,
                Math.Min(totalLength, distAlong + BearingLookaheadMeters));

            double metersPerDegreeLon = MetersPerDegreeLat * Math.Cos(from.Lat * Math.PI / 180.0);
            double dx = (to.Lon - from.Lon) * metersPerDegreeLon;
            double dy = (to.Lat - from.Lat) * MetersPerDegreeLat;
            if (dx == 0 && dy == 0) return double.NaN;

            // atan2(east, north) gives a compass bearing directly: 0 = north, 90 = east.
            double degrees = Math.Atan2(dx, dy) * 180.0 / Math.PI;
            return degrees < 0 ? degrees + 360.0 : degrees;
        }

        /// <summary>The point that many metres along the route, interpolated within whichever
        /// segment contains that distance.</summary>
        private static GeoPoint PointAtDistance(IList<GeoPoint> geometry, double[] cumulativeDistances, double distance)
        {
            int n = geometry.Count;
            if (distance <= 0) return geometry[0];
            if (distance >= cumulativeDistances[n - 1]) return geometry[n - 1];

            for (int i = 0; i < n - 1; i++)
            {
                if (distance > cumulativeDistances[i + 1]) continue;
                double span = cumulativeDistances[i + 1] - cumulativeDistances[i];
                double t = span > 0 ? (distance - cumulativeDistances[i]) / span : 0;
                return Interpolate(geometry[i], geometry[i + 1], t);
            }
            return geometry[n - 1];
        }

        /// <summary>NOTE the argument order - GeoPoint's constructor is (lon, lat), NOT (lat, lon).</summary>
        private static GeoPoint Interpolate(GeoPoint a, GeoPoint b, double t)
        {
            return new GeoPoint(a.Lon + (b.Lon - a.Lon) * t, a.Lat + (b.Lat - a.Lat) * t);
        }

        /// <summary>Projects (fixLat,fixLon) onto the segment [a,b] in a local flat-metres space
        /// (accurate enough at route-following scale - hundreds of metres to tens of km, not
        /// global), returning the along-route distance (cumulative distance at the projected
        /// point) and the perpendicular off-route distance.</summary>
        private static void ProjectOntoSegment(GeoPoint a, GeoPoint b, double fixLat, double fixLon,
            double cumulativeAtA, double cumulativeAtB, out double distanceAlong, out double distanceFromRoute,
            out double fractionAlongSegment)
        {
            // Local metres, referenced off segment start a - fine over one segment's own short
            // span even though PolylineRanker's own mercator space is used for a whole route.
            double metersPerDegreeLon = MetersPerDegreeLat * Math.Cos(a.Lat * Math.PI / 180.0);

            double ax = 0, ay = 0;
            double bx = (b.Lon - a.Lon) * metersPerDegreeLon, by = (b.Lat - a.Lat) * MetersPerDegreeLat;
            double px = (fixLon - a.Lon) * metersPerDegreeLon, py = (fixLat - a.Lat) * MetersPerDegreeLat;

            double dx = bx - ax, dy = by - ay;
            double segLenSq = dx * dx + dy * dy;
            double t = segLenSq > 0 ? ((px - ax) * dx + (py - ay) * dy) / segLenSq : 0;
            t = Math.Max(0.0, Math.Min(1.0, t));

            double cx = ax + t * dx, cy = ay + t * dy;
            distanceFromRoute = Math.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy));
            distanceAlong = cumulativeAtA + t * (cumulativeAtB - cumulativeAtA);
            fractionAlongSegment = t;
        }

        private static double MetersBetween(GeoPoint a, GeoPoint b)
        {
            double metersPerDegreeLon = MetersPerDegreeLat * Math.Cos((a.Lat + b.Lat) * 0.5 * Math.PI / 180.0);
            double dx = (b.Lon - a.Lon) * metersPerDegreeLon;
            double dy = (b.Lat - a.Lat) * MetersPerDegreeLat;
            return Math.Sqrt(dx * dx + dy * dy);
        }
    }
}
