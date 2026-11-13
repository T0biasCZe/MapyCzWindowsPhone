using System;
using System.Collections.Generic;

namespace MapRender.Poi
{
    /// <summary>One drawn POI icon and where it ended up on screen, for hit testing.</summary>
    public struct PoiHitTarget
    {
        /// <summary>Icon centre in SCREEN pixels, including any same-mark or collision nudge.</summary>
        public double ScreenX;
        public double ScreenY;
        /// <summary>Half the icon's on-screen size - the hit box is this inflated by the tap slop.</summary>
        public double HalfSize;
        /// <summary>The POI this icon stands for.</summary>
        public PoiPlacement Poi;
        /// <summary>False when this POI lost arbitration and is not on screen. Still hit-testable:
        /// a suppressed icon's POI is exactly what the user is trying to reach when several sit on
        /// top of each other, and it is anchored at the position it WOULD have had.</summary>
        public bool Drawn;
        /// <summary>Host-specific icon handle (a WPF ImageSource on desktop), passed through so a
        /// chooser can show the icon next to the name without re-resolving it.</summary>
        public object Icon;
    }

    /// <summary>
    /// Picks the POIs under a click or tap.
    ///
    /// Deliberately returns EVERY hit, nearest first, rather than just the best one. On a phone
    /// two icons a few pixels apart cannot be told apart by a fingertip, so the UI has to offer a
    /// choice - and that is only possible if the hit test never silently discards the runners-up.
    /// The desktop viewer uses the same list, which keeps the two hosts honest about behaving the
    /// same way.
    ///
    /// SUPPRESSED POIs ARE INCLUDED. Where several POIs crowd one spot the collision pass draws
    /// only some of them, but the ones it dropped are still there in the data and are frequently
    /// the ones being reached for - a hidden POI that cannot be tapped is simply unreachable.
    /// Callers anchor a suppressed target at the position it would have occupied.
    /// </summary>
    public static class PoiHitTester
    {
        /// <summary>
        /// Hits under (x, y), nearest centre first. <paramref name="slop"/> widens every icon's
        /// box - 0 for a mouse, a fingertip's worth on a touch screen. A target counts as hit when
        /// the point is inside its (inflated) square, so a nudged icon is picked where it is
        /// DRAWN, not where its POI actually is.
        /// </summary>
        public static List<PoiHitTarget> HitTest(IList<PoiHitTarget> targets, double x, double y, double slop)
        {
            var hits = new List<PoiHitTarget>();
            if (targets == null) return hits;

            var distances = new List<double>();
            for (int i = 0; i < targets.Count; i++)
            {
                PoiHitTarget t = targets[i];
                double half = t.HalfSize + slop;
                double dx = x - t.ScreenX;
                double dy = y - t.ScreenY;
                if (dx < -half || dx > half || dy < -half || dy > half) continue;
                hits.Add(t);
                distances.Add(dx * dx + dy * dy);
            }

            // Small n (a handful at most), so an insertion sort keeps it simple and stable -
            // equal-distance hits stay in draw order, which is the order the user sees them
            // stacked.
            for (int i = 1; i < hits.Count; i++)
            {
                PoiHitTarget t = hits[i];
                double d = distances[i];
                int j = i - 1;
                while (j >= 0 && distances[j] > d)
                {
                    hits[j + 1] = hits[j];
                    distances[j + 1] = distances[j];
                    j--;
                }
                hits[j + 1] = t;
                distances[j + 1] = d;
            }
            return hits;
        }
    }
}
