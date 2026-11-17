using System;

namespace MapRender.Style
{
    /// <summary>
    /// Base type for every &lt;...symbolizer&gt; entry in map_tourist.xml's &lt;symbolizers&gt;
    /// catalog. See BR4-FORMAT-SPEC.md section 11 for the full paint-order/pipeline writeup
    /// this is built from - real attribute names re-verified directly against the file
    /// (earlier hyphen-stripping regex bugs during investigation are NOT reflected here).
    /// </summary>
    public abstract class Symbolizer
    {
        public string Name { get; set; }
    }

    /// <summary>&lt;linesymbolizer&gt; - by far the most common (7300 of 11698 catalog
    /// entries). Covers every road/path/trail/railway/watercourse/power-line stroke,
    /// including casing-then-fill pairs sharing one typeId in the mapping list.</summary>
    public sealed class LineSymbolizer : Symbolizer
    {
        public uint Stroke;              // packed 0xAARRGGBB, alpha always 0xFF here - see StrokeOpacity
        public float StrokeWidth;
        public float StrokeOpacity = 1f;
        public bool RoundCap;            // stroke-linecap: "round" (else "butt", the default)
        public bool RoundJoin;           // stroke-linejoin: "round" (else "miter", the default)
        public float[] DashArray;        // stroke-dasharray, null if absent (solid line)

        /// <summary>Parallel offset in px - often a per-feature linear formula (route-color
        /// counters), not a plain constant. See OffsetExpression's doc comment. Evaluate
        /// once per FEATURE via Evaluate(feature.Attributes), never cache one float per
        /// symbolizer - the same symbolizer instance is shared across many features whose
        /// formula variables differ.</summary>
        public OffsetExpression OffsetExpr = OffsetExpression.Zero;
    }

    /// <summary>&lt;polygonsymbolizer&gt; - flat-fill areas (forest, water, land-cover, ...).</summary>
    public sealed class PolygonSymbolizer : Symbolizer
    {
        public uint Fill;
        public float FillOpacity = 1f;
    }

    /// <summary>&lt;polygonpatternsymbolizer&gt; - a polygon filled with a tiled sprite
    /// (marsh hatching, bare-rock texture, ...) instead of a flat colour.</summary>
    public sealed class PolygonPatternSymbolizer : Symbolizer
    {
        public string ImgSrc;
        public float Width;
        public float Height;
    }

    /// <summary>&lt;circlesymbolizer&gt; - a filled/outlined disc at a point (used for e.g.
    /// the small dots along a numbered-road shield chain, not a sprite image despite the
    /// imgSrc attribute - imgSrc here is a placeholder key, not a real asset).</summary>
    public sealed class CircleSymbolizer : Symbolizer
    {
        public uint Color;
        public uint? OutlineColor;       // null when outlineColor="none"
        public float OutlineWidth;
        public float Radius;
    }

    /// <summary>&lt;buildingsymbolizer&gt; - a polygon fill plus an offset drop-shadow copy
    /// drawn underneath (shadow-angle degrees, shadow-length in px).</summary>
    public sealed class BuildingSymbolizer : Symbolizer
    {
        public uint Fill;
        public float FillOpacity = 1f;
        public float ShadowAngleDegrees;
        public float ShadowLength;
    }

    /// <summary>&lt;markerssymbolizer&gt; - a repeated sprite. Splits cleanly by whether
    /// Spacing is present: with it, the sprite repeats along a LINE feature (one-way arrows,
    /// flow arrows, trail-route icons - baked into the tile, spec 6.9/Phase 3); without it,
    /// it's a single upright icon on a POINT feature (POI-style, belongs to the Phase 6
    /// upright label engine, not the tile rasterizer).</summary>
    public sealed class MarkersSymbolizer : Symbolizer
    {
        public string ImgSrc;
        public float Width;
        public float Height;
        public float? Spacing;           // null if this markers entry is a single point icon

        /// <summary>Same per-feature-formula caveat as LineSymbolizer.OffsetExpr - see
        /// OffsetExpression's doc comment.</summary>
        public OffsetExpression OffsetExpr = OffsetExpression.Zero;
        public bool DirectionAuto;       // everything but direction="up": rotate the sprite to the line's tangent
        public string Transform;         // raw "scale(N)" string, applied at blit time - not parsed further yet
    }

    /// <summary>&lt;shieldsymbolizer&gt; - deliberately NOT parsed beyond the name here.
    /// Shields (a text label centred on a sprite frame, e.g. "E 40" road-number badges) are
    /// Phase 6b's job - same placement machinery as &lt;textsymbolizer&gt; plus one extra
    /// sprite blit underneath, not built yet. Kept as a real catalog entry (not just dropped)
    /// so a &lt;mapping&gt;'s draw-order list stays complete.</summary>
    public sealed class SkippedSymbolizer : Symbolizer
    {
        /// <summary>Always "shield" now - &lt;textsymbolizer&gt; graduated to its own real
        /// TextSymbolizer class (Phase 6a).</summary>
        public string Kind;
    }

    /// <summary>&lt;textsymbolizer&gt; - covers both the upright (Point-geometry) and curved
    /// (Line/Polygon-geometry) engines; collision is NOT implemented by this class itself,
    /// though every real attribute is parsed here so a later pass doesn't need to re-read the
    /// style file - see RENDERER-PLAN.md's Phase 6 section for the full attribute vocabulary
    /// and why it splits into two engines by geometry kind.</summary>
    public sealed class TextSymbolizer : Symbolizer
    {
        /// <summary>The element's inner-text label expression (e.g. `[text2]`) - see
        /// LabelTemplate. Only the primary run is captured; a nested &lt;format&gt; run (132
        /// real symbolizers) is not yet - see StyleReader's textsymbolizer parsing.</summary>
        public LabelTemplate Template = LabelTemplate.Empty;

        /// <summary>Resolved to a real face name already - either the direct `face-name`
        /// attribute, or (for `fontset-name`) the first &lt;font&gt; in that named fontset,
        /// per the confirmed "first face wins, the rest are script fallbacks" rule.</summary>
        public string FaceName = "Liberation Sans Narrow Bold";

        public float Size = 12f;
        public uint Fill = 0xFF000000u;

        /// <summary>Real observed values can be a per-feature attribute reference (`dy="dy"`)
        /// or a full linear formula (`dy="0.5*pocet_naucnych + ... + zluta + ... + 10.8"`),
        /// not just a constant - see OffsetExpression.</summary>
        public OffsetExpression Dx = OffsetExpression.Zero;
        public OffsetExpression Dy = OffsetExpression.Zero;

        /// <summary>"middle"/"bottom"/"top"/"auto" (vertical), "middle"/"left"/"right"/"auto"/
        /// "adjust" (horizontal) - real observed values, upright engine only.</summary>
        public string VerticalAlignment;
        public string HorizontalAlignment;

        /// <summary>Rendered as the "N offset copies behind the real glyph" technique - see
        /// LabelCandidate.HaloFill's doc comment.</summary>
        public uint? HaloFill;
        public float HaloRadius;

        /// <summary>0 = no wrapping. Native TextBlock.TextWrapping, upright engine only.</summary>
        public float WrapWidth;

        /// <summary>"center"/"left"/"right" - multi-line (wrapped) text alignment, upright
        /// engine only.</summary>
        public string JustifyAlignment;

        /// <summary>Curved engine only (Line/Polygon-geometry candidates) - real
        /// `max-char-angle-delta`/`spacing`. Default 30deg/300px match the most common real
        /// values (BR4-FORMAT-SPEC.md's Phase 6 attribute survey: 30deg on 1856 of the real
        /// line-placement symbolizers).
        ///
        /// IMPORTANT, reverse-engineered from the real wasm renderer (release-sym-v1.13.11-
        /// lib-maps-mt, "wasm decomp files/" - a symbol-preserved build, function bodies read
        /// directly from the .wat disassembly): `spacing` (CTextSymbolizer::GetSpacing, this
        /// field) is NOT the repeat interval between instances of a label along a line - that
        /// assumption was wrong. It only feeds MapControl::Common::GeometryFactory::
        /// CTextOnLineGeometryFactory's constructor, as a fallback when GetLabelPositionTolerance()
        /// is <=0: effectiveTolerance = max(spacing, textWidth) * 0.75 - some kind of search/
        /// snap tolerance for where along the line a candidate anchor is allowed to land, not
        /// yet fully traced. The real repeat interval is a SEPARATE symbolizer property,
        /// RepeatDistance below.</summary>
        public float MaxCharAngleDelta = 30f;
        public float Spacing = 300f;

        /// <summary>A &lt;shieldsymbolizer&gt; is this text on a sprite plate: the plate (imgSrc, the frame size, the "scale(N)" transform) and the distance
        /// between plates along a line. ShieldImgSrc is null for an ordinary text symbolizer.</summary>
        public string ShieldImgSrc;
        public float ShieldWidth;
        public float ShieldHeight;
        public string ShieldTransform;
        public float ShieldSpacing;

        /// <summary>Curved engine only - real `repeat-distance` (e.g. repeat-distance="200" on
        /// both the cycleroute-nazvy and hiking-route-nazvy symbolizers, confirmed alongside a
        /// same-symbolizer spacing="300" that does NOT control this - see Spacing's doc
        /// comment). This is CTextSymbolizer::GetMinRepeatDistance in the real wasm renderer,
        /// and is the `step` argument to MapControl::Anchors::CLineAnchorStorage::
        /// GenerateRepeatAnchors(step, lineLength) - see LabelCandidate.RepeatDistance's doc
        /// comment for that function's exact reverse-engineered algorithm.</summary>
        public float RepeatDistance;

        /// <summary>Real `margin` - collision-box padding (Phase 6d/CollisionIndex). Only 340
        /// of 2450 real textsymbolizers set it explicitly (dominant value 2, others 1.5/3/5/6/
        /// 10/15/20); most have none at all. &lt;=0 (the unset default) means "use
        /// CollisionIndex's own 2.0px default", NOT "no margin" - see
        /// RENDERER-PLAN.md's Phase 6d/7 implementation plan, Stage A6.</summary>
        public float Margin;
    }
}
