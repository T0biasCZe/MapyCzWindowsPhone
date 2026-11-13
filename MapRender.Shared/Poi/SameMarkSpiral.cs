using System;
using System.Collections.Generic;

namespace MapRender.Poi
{
    /// <summary>
    /// Port of MapControl::Poi::CHelixPositions (func6471) - the placement pattern the real
    /// renderer uses to spread POIs that share one position.
    ///
    /// Co-located POIs are NOT suppressed by mapy.cz. A library and an information centre, or a
    /// pub and a hotel, routinely carry identical coordinates and both are drawn, the second one
    /// nudged to the side. The engine has a whole class for this: CSameMarkPoiGroup collects the
    /// POIs sharing a mark, GetPoiOrder (func6454) assigns each a stable index within the group,
    /// and CPointPoiRenderObject::SetSameMarkPoiGroup (func6492) offsets the mark by
    ///     mark += pixelSize * step * spiral[order]
    /// clamping `order` to the last table entry.
    ///
    /// The table is a SQUARE SPIRAL of integer grid cells, generated once at startup for 10
    /// rings - (2*10-1)^2 = 361 slots - then stable-sorted so nearer slots come first. Decoded
    /// from the generator loop: for index i &gt; 0, take the smallest ring r with (2r+1)^2 &gt; i,
    /// let o = i - (2r-1)^2, side = o / 2r and p = o mod 2r, then
    ///
    ///     side 0:  ( r,        p - r + 1)
    ///     side 1:  ( r - p - 1, r       )
    ///     side 2:  (-r,        r - p - 1)
    ///     side 3:  ( p - r + 1, -r      )
    ///
    /// which walks counter-clockwise from the right-hand edge. After the nearest-first sort the
    /// order starts (0,0), then the four axis neighbours, then the diagonals - so the second POI
    /// of a pair lands directly beside the first, which is exactly what mapy.cz shows.
    ///
    /// NOT CONFIRMED: the step in pixels. CHelixPositions is constructed as
    /// (rings: 10, 20.0f, rings: 10, 10.0f) and the second float is stored on the object, but the
    /// call that turns a table entry into the float SetSameMarkPoiGroup receives is behind a
    /// virtual dispatch that was not traced. 20.0f matching the pointsymbolizer's width="20" - one
    /// icon step - is a reading, not a proof. It is exposed as a parameter for that reason.
    /// </summary>
    public static class SameMarkSpiral
    {
        /// <summary>Ring count the real CHelixPositions is built with.</summary>
        public const int Rings = 10;

        private static readonly float[] OffsetX;
        private static readonly float[] OffsetY;

        static SameMarkSpiral()
        {
            int side = (Rings << 1) - 1;
            int count = side * side;
            var xs = new int[count];
            var ys = new int[count];
            for (int i = 0; i < count; i++) Generate(i, out xs[i], out ys[i]);

            // The real code stable-sorts the generated table before use. Sorting nearest-first is
            // what makes slot 1 an adjacent cell rather than a far corner; stability keeps the
            // generator's counter-clockwise order among equidistant slots, so the choice among
            // the four axis neighbours is reproducible rather than arbitrary.
            var index = new int[count];
            for (int i = 0; i < count; i++) index[i] = i;
            var keys = new double[count];
            for (int i = 0; i < count; i++) keys[i] = (double)xs[i] * xs[i] + (double)ys[i] * ys[i];
            var ordered = new List<int>(index);
            ordered.Sort((a, b) =>
            {
                int c = keys[a].CompareTo(keys[b]);
                return c != 0 ? c : a.CompareTo(b); // index tiebreak == stable sort
            });

            OffsetX = new float[count];
            OffsetY = new float[count];
            for (int i = 0; i < count; i++)
            {
                OffsetX[i] = xs[ordered[i]];
                OffsetY[i] = ys[ordered[i]];
            }
        }

        /// <summary>Number of distinct slots before the pattern has to start reusing the last one.</summary>
        public static int SlotCount { get { return OffsetX.Length; } }

        /// <summary>
        /// Grid offset for the given index within a same-mark group. Multiply by the step to get
        /// pixels. Out-of-range indices clamp to the last slot, matching the real code's
        /// `order &lt; size ? table[order] : end - 1`.
        /// </summary>
        public static void GetOffset(int order, out float x, out float y)
        {
            if (order < 0) order = 0;
            if (order >= OffsetX.Length) order = OffsetX.Length - 1;
            x = OffsetX[order];
            y = OffsetY[order];
        }

        /// <summary>The raw generator, before the nearest-first sort - the decoded form of
        /// CHelixPositions' inner loop.</summary>
        private static void Generate(int i, out int x, out int y)
        {
            if (i == 0) { x = 0; y = 0; return; }

            int r = 0;
            while (((2 * r + 1) * (2 * r + 1)) <= i) r++;

            int o = i - (2 * r - 1) * (2 * r - 1);
            int per = 2 * r;
            int sideIndex = o / per;
            int p = o % per;

            switch (sideIndex)
            {
                case 0: x = r; y = p - r + 1; break;
                case 1: x = r - p - 1; y = r; break;
                case 2: x = -r; y = r - p - 1; break;
                default: x = p - r + 1; y = -r; break;
            }
        }
    }
}
