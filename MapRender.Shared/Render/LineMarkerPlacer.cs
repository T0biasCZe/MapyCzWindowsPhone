using System;
using System.Collections.Generic;
using MapRender.Raster;
using MapRender.Style;

namespace MapRender.Render
{
    /// <summary>
    /// Places a repeating sprite along a line at a fixed spacing (MarkersSymbolizer entries
    /// with Spacing set - one-way arrows, flow-direction arrows, trail-route dashes; see
    /// RENDERER-PLAN.md's Context section for why these are baked into the tile rather than
    /// treated as always-upright overlay markers). NOT used for the ~11 markers without
    /// Spacing (upright POI-style icons on Point geometry) - those are Phase 6 territory.
    /// </summary>
    public static class LineMarkerPlacer
    {
        /// <param name="offset">Already-evaluated OffsetExpression result for this specific
        /// feature (see OffsetExpression's doc comment) - not sym.OffsetExpr itself, which is
        /// shared across every feature this symbolizer draws and may be a per-feature
        /// formula, not a constant.</param>
        /// <param name="outMarkers">Optional - when supplied, every sprite actually blitted is
        /// also reported here so the label pass can treat it as a collision obstacle (a bike
        /// route's shield vs. that route's name, the case that prompted this). Positions are
        /// written in GLOBAL display-tile pixel space via globalOffsetX/Y, matching
        /// LabelCandidate.Polyline's convention - see MarkerPlacement.</param>
        /// <param name="globalOffsetX">Added to each marker's buffer-space X to convert it to
        /// global display-tile pixel space; callers pass displayX*outputSize - margin.</param>
        /// <param name="tileScale">PHONE-TILE-SCALE-PLAN.md's render scale (1.0/1.5/2.0) -
        /// applied on top of the sprite's own "scale(N)" style transform, so spacing/offset/
        /// sprite footprint all grow with the tile's pixel budget like every other style-driven
        /// pixel value. The bitmap itself isn't re-rasterized at higher detail (see the plan's
        /// scope-boundary note) - it just occupies more screen pixels, same softness caveat as
        /// PolygonPatternSymbolizer.</param>
        public static void PlaceAlongLine(IReadOnlyList<Vec2> points, MarkersSymbolizer sym, float offset, SpriteImage sprite, PixelBuffer target,
            List<MapRender.Label.MarkerPlacement> outMarkers = null, float globalOffsetX = 0f, float globalOffsetY = 0f, float tileScale = 1f)
        {
            if (points.Count < 2 || sprite == null || sym.Spacing == null) return;
            float spacing = sym.Spacing.Value * tileScale;
            if (spacing <= 0f) return;

            // The sprite files are authored at 1.5x of the size the style gives the marker (width/height): the style's own size is what the real
            // engine draws, so the sprite is brought to it first - otherwise every marker along a line comes out one and a half times too big.
            float styleFit = sym.Width > 0f && sprite.Width > 0 ? sym.Width / sprite.Width : 1f;
            float scale = styleFit * SpriteKeyParser.ParseScale(sym.Transform) * tileScale;
            float rotate = SpriteKeyParser.ParseRotateDegrees(sym.Transform) * (float)Math.PI / 180f;
            float traveled = 0f;
            float next = spacing / 2f; // start half a spacing in, not right at the line's own start

            for (int i = 0; i < points.Count - 1; i++)
            {
                Vec2 a = points[i], b = points[i + 1];
                Vec2 delta = b - a;
                float segLen = delta.Length();
                if (segLen < 1e-4f) continue;
                Vec2 dir = new Vec2(delta.X / segLen, delta.Y / segLen);
                Vec2 normal = dir.PerpCcw();

                while (traveled + segLen >= next)
                {
                    float t = next - traveled;
                    Vec2 pos = a + dir * t + normal * offset;

                    // Sprite artwork is authored pointing right/east (its own positive-X) as
                    // its forward direction - CONFIRMED visually against the real
                    // smer-toku-z-linie ("flow direction from line") sprite via
                    // Br4Decoder.exe spritetest: an initial +90-degree "assumed pointing up"
                    // guess made a horizontal, due-east line's markers point straight down
                    // instead of east, which was clearly wrong once actually rendered. No
                    // offset needed - the marker's own angle already lines up with atan2.
                    float angle = (sym.DirectionAuto ? (float)Math.Atan2(dir.Y, dir.X) : 0f) + rotate;
                    SpriteBlitter.Blit(target, sprite, pos, scale, angle);

                    if (outMarkers != null)
                    {
                        // Same centre, scale and angle the blit just used, so the reported box
                        // matches the pixels on screen exactly rather than approximating them.
                        outMarkers.Add(new MapRender.Label.MarkerPlacement(
                            new Vec2(pos.X + globalOffsetX, pos.Y + globalOffsetY),
                            sprite.Width * scale / 2f,
                            sprite.Height * scale / 2f,
                            angle));
                    }

                    next += spacing;
                }
                traveled += segLen;
            }
        }
    }
}
