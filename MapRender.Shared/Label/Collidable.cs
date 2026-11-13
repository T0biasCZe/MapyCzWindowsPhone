using System.Collections.Generic;
using MapRender.Raster;

namespace MapRender.Label
{
    /// <summary>
    /// One axis-aligned-or-rotated quad (an oriented bounding box, OBB) in screen-pixel
    /// space, in consistent (clockwise or counter-clockwise, doesn't matter which as long as
    /// it's consistent) corner order - Corners[0..3] going around the quad, not diagonal
    /// pairs. Matches the real wasm renderer's CCollisionInfo::AddBox, which takes 4 explicit
    /// corner points rather than a center+size+angle - see RENDERER-PLAN.md's Phase 6d/7
    /// implementation plan, Stage A5/6d.6 item 2.
    /// </summary>
    public struct CollisionQuad
    {
        public Vec2 C0, C1, C2, C3;

        public CollisionQuad(Vec2 c0, Vec2 c1, Vec2 c2, Vec2 c3)
        {
            C0 = c0; C1 = c1; C2 = c2; C3 = c3;
        }

        /// <summary>Convenience for the common upright-label case: an axis-aligned rect at
        /// (x,y) with the given width/height, corners in clockwise order starting top-left.</summary>
        public static CollisionQuad AxisAligned(float x, float y, float width, float height)
        {
            return new CollisionQuad(
                new Vec2(x, y),
                new Vec2(x + width, y),
                new Vec2(x + width, y + height),
                new Vec2(x, y + height));
        }

        public IEnumerable<Vec2> Corners()
        {
            yield return C0;
            yield return C1;
            yield return C2;
            yield return C3;
        }
    }

    /// <summary>
    /// One thing that can collide - deliberately NOT "a label". A Collidable is a box (or, for
    /// a curved label, several boxes - one per glyph) plus a margin, a priority, and a layer/
    /// collide-mask - the same generic shape the real engine's CCollisionInfo has (layer +
    /// TFlags&lt;ECollisionLayer&gt; for IsCollisionFor/CanCollideWith + margin + repeat hash/
    /// distance - see RENDERER-PLAN.md's Phase 6d/7 implementation plan, Stage A2). Built this
    /// way from day one so Phase 7's POI icons register into the SAME CollisionIndex later as
    /// just another Layer value, not a special case requiring a second collision system.
    ///
    /// Deliberate simplification vs. the real engine (flagged, not hidden): the real
    /// CCollisionGroup concept (a separate grouping mechanism beyond layer flags) is NOT
    /// modelled here - the Layer bitmask alone covers "which kinds may overlap which" for now.
    /// </summary>
    public sealed class Collidable
    {
        /// <summary>>=1. A point label is one box; a curved label is one box per glyph (see
        /// Stage B3) so a crowded area can reject individual characters' worth of overlap
        /// detection consistently with how the real engine's multi-AddBox design works,
        /// though this project rejects the WHOLE candidate if any box collides, not a partial
        /// label - see TryPlace's doc comment.</summary>
        public CollisionQuad[] Boxes;

        /// <summary>Style `margin`, already resolved to CollisionIndex's default (2.0px) if
        /// the symbolizer didn't set one - see LabelCandidate.Margin's doc comment.</summary>
        public float Margin;

        /// <summary>Packed priority - see CollisionIndex.PackStaticOrder. Sorted ascending;
        /// lowest value is placed first and wins any collision against a later one.</summary>
        public ulong StaticOrder;

        /// <summary>Bit index (0..N), NOT a bitmask itself - e.g. 0=text, 1=POI icon (Phase 7).
        /// Compared against CanCollideWith to decide whether two collidables are even tested
        /// against each other at all.</summary>
        public int Layer;

        /// <summary>Bitmask of Layer values this collidable actually tests against. A layer
        /// bit not set here means "never rejected by that layer" - e.g. two layers that are
        /// allowed to legitimately overlap (not yet a real case in this project, but the real
        /// engine's SetCanCollideWith exists for exactly this).</summary>
        public int CanCollideWith;

        /// <summary>FNV-1a-64 of the resolved label text (Fnv1a64.Hash), or 0 if this
        /// candidate should never be repeat-suppressed against its own siblings (e.g. a
        /// one-off point label). 0 is a valid real FNV-1a-64 output in principle but
        /// astronomically unlikely for real text, and the real engine's own
        /// GetRepeatTextHash has the same "0 = none" convention for a candidate that was
        /// never a repeat-instance candidate at all.</summary>
        public ulong RepeatTextHash;

        /// <summary>Style `repeat-distance` (raw XML pixel value) - used ONLY as the
        /// repeat-suppression radius here (Stage B4), NOT as DrawCurvedLabel's placement step
        /// (see LabelCandidate.RepeatDistance's doc comment for why that's a separate,
        /// unresolved unit-conversion problem). &lt;=0 disables repeat-suppression for this
        /// collidable.</summary>
        public float MinRepeatDistance;

        /// <summary>Set by CollisionIndex.TryPlace on success - lets a caller correlate which
        /// LabelCandidate a given Collidable came from without a parallel dictionary. Not used
        /// by CollisionIndex itself.</summary>
        public object Tag;

        // Cached bounds of all boxes (lazily, by CollisionIndex): a cheap reject before any SAT test.
        internal bool BoundsValid;
        internal float MinX, MinY, MaxX, MaxY;
    }
}
