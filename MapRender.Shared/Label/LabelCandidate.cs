using System.Collections.Generic;
using MapRender.Raster;

namespace MapRender.Label
{
    /// <summary>Point (upright, e.g. city/POI names) or Line (curved, e.g. road/trail names -
    /// Phase 6c) - see RENDERER-PLAN.md's Phase 6 "two engines, split by geometry kind".</summary>
    public enum LabelGeometryKind
    {
        Point,
        Line,
    }

    /// <summary>
    /// One resolved, ready-to-draw text label. Produced by TileRenderer.Render's labels
    /// out-param, alongside the tile's pixels - kept separate from PixelBuffer entirely since
    /// text is NOT baked into tiles (drawn in screen space so it can stay upright/re-oriented
    /// under rotation - see RENDERER-PLAN.md's Phase 6 section). Both engines' fields live
    /// on one class rather than a subclass hierarchy - simpler for a caller that has to
    /// iterate a mixed list anyway, and the two engines' fields don't overlap in practice
    /// (a Point candidate leaves the line-only fields at their defaults, and vice versa).
    /// </summary>
    public sealed class LabelCandidate
    {
        public string Text;
        public string FaceName;
        public float Size;
        public uint Fill;

        /// <summary>Real observed halo-fill/halo-radius, or null/0 if the symbolizer had none.
        /// Phase 6b: rendered as the classic "N offset copies behind the real glyph" technique
        /// (see RENDERER-PLAN.md's Phase 6 "Halo" bullet) - approximates a real outline without
        /// needing per-glyph outline geometry on either engine.</summary>
        public uint? HaloFill;
        public float HaloRadius;

        /// <summary>0 = no wrapping. Real `wrap-width` in the same pixel units `Size` already
        /// uses.</summary>
        public float WrapWidth;

        /// <summary>"middle"/"bottom"/"top"/"auto" (vertical), "middle"/"left"/"right"/"auto"/
        /// "adjust" (horizontal), "center"/"left"/"right" (justify, multi-line only) - real
        /// observed style values, passed through as-is rather than parsed into an enum since
        /// each engine's placement code just does a handful of string comparisons.</summary>
        public string VerticalAlignment;
        public string HorizontalAlignment;
        public string JustifyAlignment;

        public LabelGeometryKind Kind;

        /// <summary>Point kind only: anchor position (already includes the symbolizer's own
        /// dx/dy, resolved per-feature via OffsetExpression) in the display tile's own
        /// 0..256 pixel space - same convention TileTransform.Apply produces minus the render
        /// buffer's Margin, so it's directly usable as "pixels from this tile's top-left
        /// corner" by a caller that already knows where that corner is on screen.</summary>
        public float X;
        public float Y;

        /// <summary>Line kind only: the feature's polyline in GLOBAL display-tile pixel space
        /// at the current zoom (displayX*TileRenderer.OutputSize + local, NOT the 0..256
        /// space local to whichever single tile decoded it) - a continuous, stable coordinate
        /// system across every display tile, deliberately NOT per-tile-local the way Point
        /// kind's X/Y still is. This is what lets LineAssembler (Phase 6d, Stage B5) merge a
        /// road's fragments from neighboring tiles by endpoint proximity regardless of which
        /// tile originally decoded each piece - see LineAssembler's doc comment. NOT yet
        /// projected into screen space or rotated - the curved engine (Phase 6c) does that
        /// per-frame, same as the upright engine already does for Point candidates' X/Y, so
        /// heading changes/reading-direction flips can be recomputed cheaply without
        /// re-collecting from the tile.
        ///
        /// Corrected 2026-08-28 (real .wat/.dcmp evidence, CAnchorGeometryUpdater::
        /// GenerateMissingAnchors): LineAssembler's merge is only actually USED for
        /// RepeatDistance&lt;=0 candidates (the real engine's single-anchor path, which does
        /// want the whole assembled line's length). A RepeatDistance&gt;0 candidate is drawn
        /// straight from its own RAW, unmerged Polyline - the real engine generates repeat
        /// anchors per line PART, from that part's own length alone, never a merged whole-line
        /// length - see DrawCurvedLabel's doc comment in MainWindow.xaml.cs for the full
        /// citation. This global coordinate space is still useful even for the unmerged/repeat
        /// case (continuous across tiles, so nothing tile-boundary-relative needs recomputing),
        /// just not used to MERGE those candidates' geometry together.</summary>
        public List<Vec2> Polyline;

        /// <summary>Line kind only, set by LineAssembler: where each ORIGINAL per-tile fragment
        /// begins inside the assembled <see cref="Polyline"/>. Part k spans vertices
        /// PartVertexStarts[k] .. PartVertexStarts[k+1] (the boundary vertex is SHARED between
        /// consecutive parts), and the last part ends at Polyline.Count-1. Null/empty for a
        /// candidate that never went through the assembler.
        ///
        /// This is this project's equivalent of the real engine's
        /// MapControl::Common::CMultipartLine part list, and it exists for one specific
        /// reason (see RENDERER-PLAN.md's collision/anchor-stability fix): the real renderer
        /// generates repeat anchors PER PART, from that part's own length
        /// (CAnchorGeometryUpdater::GenerateMissingAnchors -> GenerateRepeatAnchors(step,
        /// GetLinePartLength(line, partIndex))), while laying the resulting TEXT out along the
        /// whole multipart line, freely crossing part boundaries (CMultipartLine's segment
        /// walk is global across the chain, not part-local). Anchoring per part is what makes
        /// label positions stable while panning - a part's own length is fixed at tile-decode
        /// time and does not change when some OTHER tile loads or evicts, whereas anything
        /// derived from the whole assembled chain's current length shifts every time the
        /// active tile set changes.</summary>
        public int[] PartVertexStarts;

        /// <summary>Line kind only: real `max-char-angle-delta` (degrees) - reject a placement
        /// whose per-character turn exceeds this (a label bent sharply enough to look broken,
        /// not just curved).</summary>
        public float MaxCharAngleDeltaDegrees;

        /// <summary>Line kind only: real `spacing` attribute value, kept for now but NOT the
        /// repeat interval - see TextSymbolizer.Spacing's doc comment (reverse-engineered from
        /// the real wasm renderer: this feeds a label-position-tolerance fallback, a different
        /// subsystem, not confirmed to affect repeat placement at all). Use RepeatDistance
        /// below for the actual repeat interval.</summary>
        public float Spacing;

        /// <summary>Line kind only: real `repeat-distance` - the `step` argument to the real
        /// engine's MapControl::Anchors::CLineAnchorStorage::GenerateRepeatAnchors(step,
        /// lineLength), reverse-engineered directly from release-sym-v1.13.11-lib-maps-mt's
        /// .wat disassembly ("wasm decomp files/" in the repo root - a symbol-preserved build,
        /// so real C++ method names/bodies are readable). Confirmed exact algorithm:
        ///   if (lineLength &lt; step * 0.5) -&gt; no anchors at all (too short to bother)
        ///   count = round(lineLength / step)          // roundf, ties away from zero
        ///   if (count == 1) -&gt; ONE anchor, dead center: lineLength * 0.5
        ///   else            -&gt; `count` anchors, each centered in its own equal share:
        ///                       anchor[i] = (lineLength / count) * (i + 0.5)
        /// Each anchor is the CENTER of that instance's text, not its start - unlike this
        /// project's original greedy "start at 0, step until it doesn't fit" loop, which
        /// explains several real mismatches the user found by comparing side-by-side against
        /// mapy.cz: it renders noticeably fewer instances (round() vs "pack in as many as
        /// physically fit"), a single instance on a straight/short line is always centered
        /// (the count==1 special case), and repeated instances look shifted relative to this
        /// renderer's left-packed placement (they're each centered in an even division of the
        /// line instead).
        ///
        /// CAUTION - this raw value is NOT currently used as DrawCurvedLabel's step, despite
        /// being the real engine's own `step` input to GenerateRepeatAnchors: real data shows
        /// repeat-distance="50" for "Pod Ostrou hůrkou"'s symbolizer, and using 50 tile-PIXELS
        /// directly crammed repeats together far worse than before this field existed (real
        /// screenshot: the name repeating so densely only "Pod os" fit before the next copy).
        /// The real engine's actual step (CAnchorGeometryUpdater::SetAnchorRepeatCfg, per the
        /// same .wat) is (repeatDistance + something) * ZoomToMercatorsPerPixel(a REFERENCE
        /// zoom) - a world-space Mercator distance calibrated at some fixed zoom, not a raw
        /// pixel count at whatever zoom is currently rendering, and this project's
        /// totalLength/textLength are plain tile-pixel numbers - so the XML value was never
        /// directly comparable. The reference-zoom constant isn't pinned down yet. Kept on the
        /// candidate for whenever that conversion gets worked out; DrawCurvedLabel currently
        /// falls back to a Spacing/textLength-based step instead.</summary>
        public float RepeatDistance;

        /// <summary>Line kind only: the symbolizer's `dy` (resolved per-feature via
        /// AttributeOrConstant, same as the Point engine's X/Y already fold their dx/dy in -
        /// see BR4-FORMAT-SPEC.md's real observed values, e.g. dy="-15.95" on a cycleroute-name
        /// symbolizer, dy="0.5*pocet_naucnych + ... + 10.8" on a hiking-route one). NOT a screen
        /// Y offset here - applied perpendicular to the path's local tangent at each character
        /// (same sign convention as the Point engine: negative = toward the glyph's own "up",
        /// positive = toward its "down", both relative to the glyph's own upright orientation
        /// before that character's tangent-angle rotation is applied - see PlaceCurvedInstance).
        /// This is what keeps a road's own name centered ON the line while a route/trail name
        /// sharing that line renders consistently offset to one side of it instead of stacked
        /// illegibly on top - e.g. a naučná stezka name above its dashed line, a cycle route's
        /// number/name below it.</summary>
        public float PerpendicularOffset;

        /// <summary>Real `margin` (both kinds) - collision-box padding, Phase 6d. &lt;=0 means
        /// the symbolizer didn't set one; CollisionIndex applies its own 2.0px default in that
        /// case rather than treating it as "no margin" - see TextSymbolizer.Margin's doc
        /// comment and RENDERER-PLAN.md's Phase 6d/7 implementation plan, Stage A6.</summary>
        public float Margin;

        /// <summary>Both kinds, Phase 6d - the candidate's position in its zoom's
        /// &lt;mapping&gt; draw-order list (ZoomMapping.Entries), used as CollisionIndex's
        /// placeholder collision priority (lower = higher priority = placed first) since the
        /// real style file carries no explicit priority/order/rank attribute anywhere - see
        /// RENDERER-PLAN.md's Phase 6d/7 implementation plan, Stage A4.</summary>
        public int DrawOrderIndex;
    }
}
