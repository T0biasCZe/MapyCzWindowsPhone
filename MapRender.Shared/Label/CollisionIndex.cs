using System;
using System.Collections.Generic;
using MapRender.Raster;

namespace MapRender.Label
{
    /// <summary>
    /// Generic viewport-space collision arbiter - Phase 6d, Stage A of RENDERER-PLAN.md's
    /// "Phase 6d/7 implementation plan". Deliberately generic (see Collidable's doc comment):
    /// nothing here knows or cares whether a Collidable is a text label or a POI icon.
    ///
    /// Two real deviations from the actual wasm renderer, both deliberate and both flagged
    /// (see 6d.6/Stage A's doc comments for the citations):
    /// - Broadphase is a uniform bucket grid, not the real engine's AABB quadtree - a small,
    ///   fixed-size viewport with roughly uniform label density is exactly the case where a
    ///   grid matches or beats a quadtree while being simpler and allocation-lighter.
    /// - Margin is applied as an expanded SAT projection interval (mathematically a Minkowski
    ///   expansion approximation), not as literal per-vertex edge-normal displacement the way
    ///   CCollisionBox::UpdateMarginVectors does it - equivalent for the separating-axis test
    ///   itself, simpler to implement, very slightly different right at a quad's rounded
    ///   corners (an approximation, not exact).
    ///
    /// Usage per rebuild: Reset(viewportW, viewportH), then TryPlace(candidate) for every
    /// Collidable in priority order (lowest StaticOrder first) - only draw what TryPlace
    /// returns true for.
    /// </summary>
    public sealed class CollisionIndex
    {
        /// <summary>Default margin (px) applied when a symbolizer set none - see
        /// TextSymbolizer.Margin's doc comment: only 340/2450 real textsymbolizers set an
        /// explicit margin, and the dominant explicit value is 2.</summary>
        public const float DefaultMargin = 2.0f;

        private const float CellSize = 64f;

        private struct CellKey : IEquatable<CellKey>
        {
            public int X, Y;
            public CellKey(int x, int y) { X = x; Y = y; }
            public bool Equals(CellKey other) => X == other.X && Y == other.Y;
            public override bool Equals(object obj) => obj is CellKey ck && Equals(ck);
            public override int GetHashCode() => unchecked(X * 397 ^ Y);
        }

        private readonly Dictionary<CellKey, List<int>> _grid = new Dictionary<CellKey, List<int>>();
        private readonly List<Collidable> _accepted = new List<Collidable>();
        private readonly HashSet<int> _candidateBuffer = new HashSet<int>();

        public void Reset(int viewportWidth, int viewportHeight)
        {
            _grid.Clear();
            _accepted.Clear();
        }

        /// <summary>Packs (orderLayer, major, minor) into one u64 exactly the way the real
        /// engine's CCollisionObject::SetStaticCollisionOrder does (RENDERER-PLAN.md Phase 6d
        /// §6d.6 item 1, .wat line 274615) - ascending sort, lowest value placed first and
        /// wins. orderLayer is 2 bits (0..3, matches the real ECollisionOrderLayer width);
        /// major/minor are each clamped to 31 bits (0x7FFFFFFF), matching the real packing's
        /// own bit widths.</summary>
        public static ulong PackStaticOrder(int orderLayer, uint major, uint minor)
        {
            return ((ulong)((uint)orderLayer & 0x3u) << 62)
                 | (((ulong)major & 0x7FFFFFFFu) << 31)
                 | ((ulong)minor & 0x7FFFFFFFu);
        }

        /// <summary>Attempts to place one collidable. Returns false (and does NOT register it)
        /// if it collides with anything already accepted, per real-vs-real overlap (SAT, A5)
        /// or repeat-distance suppression against a same-text sibling (B4) - a caller must
        /// process candidates in ascending StaticOrder and skip drawing on false. On success,
        /// every box is inserted into the grid so later candidates test against it.
        ///
        /// A curved label's Collidable may carry several Boxes (one per glyph) - the WHOLE
        /// candidate is rejected if ANY box collides with anything already placed; a partial
        /// label is never drawn (Stage B3).</summary>
        /// <summary>Inserts a collidable UNCONDITIONALLY - no collision test, never rejected.
        /// For things that are already on screen by the time arbitration runs and therefore
        /// cannot be dropped: line-following sprites (route shields, one-way/flow arrows) are
        /// rasterized into the tile bitmap by TileRenderer, so text must yield to them rather
        /// than the other way round. See MarkerPlacement's doc comment for the real engine's
        /// equivalent (markers and text share one collision scene there too). Call these before
        /// any TryPlace so every later candidate tests against them.</summary>
        public void AddObstacle(Collidable c)
        {
            if (c.Boxes == null || c.Boxes.Length == 0) return;
            int newIndex = _accepted.Count;
            _accepted.Add(c);
            foreach (var box in c.Boxes)
                InsertIntoGrid(box, newIndex);
        }

        /// <summary>Tests a collidable against everything already in the index WITHOUT
        /// inserting it - the query half of TryPlace. Lets a caller ask "would this placement
        /// hit anything?" and react by moving it rather than dropping it: the curved-text
        /// engine uses it against a marker-only index to slide a route name along its line
        /// until it clears the route's own icons.</summary>
        public bool Overlaps(Collidable c)
        {
            if (c.Boxes == null || c.Boxes.Length == 0) return false;

            // Broadphase query radius has to cover the repeat-suppression distance too, not
            // just the boxes themselves: suppression rejects a same-text sibling whose CENTRE
            // is within MinRepeatDistance, and a sibling that far away need not share a grid
            // cell with this candidate at all. Querying only the boxes' own cells silently
            // missed those siblings (they'd never even be considered), so suppression fired or
            // didn't depending on incidental cell alignment - inflate the query instead.
            float queryInflate = c.RepeatTextHash != 0 && c.MinRepeatDistance > 0 ? c.MinRepeatDistance : 0f;

            _candidateBuffer.Clear();
            foreach (var box in c.Boxes)
                CollectCandidates(box, _candidateBuffer, queryInflate);
            EnsureBounds(c);

            foreach (int idx in _candidateBuffer)
            {
                Collidable other = _accepted[idx];
                EnsureBounds(other);

                // Repeat-distance suppression - independent of, and checked before, the SAT
                // pass (matches CCollisionScene keeping IsRepeatDistanceCollision as a distinct
                // query from IsCollision - Stage B4/6d.6).
                if (c.RepeatTextHash != 0 && c.RepeatTextHash == other.RepeatTextHash)
                {
                    float minDist = Math.Max(c.MinRepeatDistance, other.MinRepeatDistance);
                    if (minDist > 0 && AnyBoxWithinDistance(c.Boxes, other.Boxes, minDist))
                        return true;
                }

                // Layer gating - both sides must allow colliding with the other's layer (a
                // symmetric "may these two categories even interact" check) before spending a
                // SAT test on them at all.
                bool aAllowsB = (c.CanCollideWith & (1 << other.Layer)) != 0;
                bool bAllowsA = (other.CanCollideWith & (1 << c.Layer)) != 0;
                if (!aAllowsB || !bAllowsA) continue;

                // Whole-label bounds first: most neighbours returned by the grid are nowhere near.
                float m = c.Margin + other.Margin;
                if (c.MaxX + m < other.MinX || other.MaxX + m < c.MinX || c.MaxY + m < other.MinY || other.MaxY + m < c.MinY) continue;

                if (AnyBoxesIntersect(c, other)) return true;
            }
            return false;
        }

        public bool TryPlace(Collidable c)
        {
            if (c.Boxes == null || c.Boxes.Length == 0) return true; // nothing to test/insert
            if (Overlaps(c)) return false;

            int newIndex = _accepted.Count;
            _accepted.Add(c);
            foreach (var box in c.Boxes)
                InsertIntoGrid(box, newIndex);
            return true;
        }

        private void CollectCandidates(CollisionQuad box, HashSet<int> outIndices, float inflate)
        {
            GetBounds(box, out float minX, out float minY, out float maxX, out float maxY);
            minX -= inflate; minY -= inflate; maxX += inflate; maxY += inflate;
            int cx0 = CellOf(minX), cx1 = CellOf(maxX);
            int cy0 = CellOf(minY), cy1 = CellOf(maxY);
            for (int cx = cx0; cx <= cx1; cx++)
                for (int cy = cy0; cy <= cy1; cy++)
                {
                    List<int> bucket;
                    if (_grid.TryGetValue(new CellKey(cx, cy), out bucket))
                        foreach (int idx in bucket)
                            outIndices.Add(idx);
                }
        }

        private void InsertIntoGrid(CollisionQuad box, int index)
        {
            GetBounds(box, out float minX, out float minY, out float maxX, out float maxY);
            int cx0 = CellOf(minX), cx1 = CellOf(maxX);
            int cy0 = CellOf(minY), cy1 = CellOf(maxY);
            for (int cx = cx0; cx <= cx1; cx++)
                for (int cy = cy0; cy <= cy1; cy++)
                {
                    var key = new CellKey(cx, cy);
                    List<int> bucket;
                    if (!_grid.TryGetValue(key, out bucket))
                    {
                        bucket = new List<int>();
                        _grid[key] = bucket;
                    }
                    bucket.Add(index);
                }
        }

        private static int CellOf(float coord) => (int)Math.Floor(coord / CellSize);

        private static void GetBounds(CollisionQuad q, out float minX, out float minY, out float maxX, out float maxY)
        {
            minX = Math.Min(Math.Min(q.C0.X, q.C1.X), Math.Min(q.C2.X, q.C3.X));
            maxX = Math.Max(Math.Max(q.C0.X, q.C1.X), Math.Max(q.C2.X, q.C3.X));
            minY = Math.Min(Math.Min(q.C0.Y, q.C1.Y), Math.Min(q.C2.Y, q.C3.Y));
            maxY = Math.Max(Math.Max(q.C0.Y, q.C1.Y), Math.Max(q.C2.Y, q.C3.Y));
        }

        private static bool AnyBoxWithinDistance(CollisionQuad[] a, CollisionQuad[] b, float distance)
        {
            float sq = distance * distance;
            foreach (var qa in a)
            {
                Vec2 ca = Center(qa);
                foreach (var qb in b)
                {
                    Vec2 cb = Center(qb);
                    float dx = ca.X - cb.X, dy = ca.Y - cb.Y;
                    if (dx * dx + dy * dy <= sq) return true;
                }
            }
            return false;
        }

        private static Vec2 Center(CollisionQuad q) =>
            new Vec2((q.C0.X + q.C1.X + q.C2.X + q.C3.X) / 4f, (q.C0.Y + q.C1.Y + q.C2.Y + q.C3.Y) / 4f);

        private static void EnsureBounds(Collidable c)
        {
            if (c.BoundsValid) return;
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            foreach (var q in c.Boxes)
            {
                float x0, y0, x1, y1;
                GetBounds(q, out x0, out y0, out x1, out y1);
                if (x0 < minX) minX = x0; if (y0 < minY) minY = y0;
                if (x1 > maxX) maxX = x1; if (y1 > maxY) maxY = y1;
            }
            c.MinX = minX; c.MinY = minY; c.MaxX = maxX; c.MaxY = maxY;
            c.BoundsValid = true;
        }

        private static bool AnyBoxesIntersect(Collidable a, Collidable b)
        {
            float combinedMargin = a.Margin + b.Margin;
            foreach (var qa in a.Boxes)
            {
                float ax0, ay0, ax1, ay1;
                GetBounds(qa, out ax0, out ay0, out ax1, out ay1);
                foreach (var qb in b.Boxes)
                {
                    float bx0, by0, bx1, by1;
                    GetBounds(qb, out bx0, out by0, out bx1, out by1);
                    // Box-vs-box bounds (with the margin) before the expensive separating-axis test.
                    if (ax1 + combinedMargin < bx0 || bx1 + combinedMargin < ax0 || ay1 + combinedMargin < by0 || by1 + combinedMargin < ay0) continue;
                    if (QuadsIntersect(qa, qb, combinedMargin))
                        return true;
                }
            }
            return false;
        }

        /// <summary>Separating Axis Theorem for two convex quads, margin applied by expanding
        /// each axis's projected interval by `margin` rather than displacing vertices - see
        /// the class doc comment for why that's equivalent for this test. Tests the (up to) 4
        /// unique edge normals of each quad - any one separating axis means no collision.</summary>
        private static bool QuadsIntersect(CollisionQuad a, CollisionQuad b, float margin)
        {
            Vec2[] ca = { a.C0, a.C1, a.C2, a.C3 };
            Vec2[] cb = { b.C0, b.C1, b.C2, b.C3 };

            for (int i = 0; i < 4; i++)
            {
                Vec2 edge = ca[(i + 1) % 4] - ca[i];
                if (!TestAxis(edge.PerpCcw(), ca, cb, margin)) return false;
            }
            for (int i = 0; i < 4; i++)
            {
                Vec2 edge = cb[(i + 1) % 4] - cb[i];
                if (!TestAxis(edge.PerpCcw(), ca, cb, margin)) return false;
            }
            return true; // no separating axis found among either quad's edge normals
        }

        private static bool TestAxis(Vec2 axis, Vec2[] ca, Vec2[] cb, float margin)
        {
            Vec2 n = axis.Normalized();
            if (n.X == 0 && n.Y == 0) return true; // degenerate (zero-length) edge - skip, not a real separating axis

            float aMin, aMax, bMin, bMax;
            Project(ca, n, out aMin, out aMax);
            Project(cb, n, out bMin, out bMax);

            return !(aMax + margin < bMin || bMax + margin < aMin);
        }

        private static void Project(Vec2[] corners, Vec2 axis, out float min, out float max)
        {
            min = max = corners[0].X * axis.X + corners[0].Y * axis.Y;
            for (int i = 1; i < corners.Length; i++)
            {
                float d = corners[i].X * axis.X + corners[i].Y * axis.Y;
                if (d < min) min = d;
                if (d > max) max = d;
            }
        }
    }
}
