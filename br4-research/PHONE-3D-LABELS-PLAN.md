# Phone 3D: text labels (Stage 3B point labels, Stage 3C line labels)

Status 2026-11-12 (end): 3B point labels and 3C road/trail names IMPLEMENTED and in use on device (road names are FLAT glyphs on the ground, placed with the real engine's glyph walker, per-zoom chains via LineAssembler; 2D/ortho placement is incremental). Deviations from this plan: no screen-space line layout (flat like mapy.cz 3D), 3B.0 shared-layout extraction skipped. See memory phone-terrain-3d 'STATUS SNAPSHOT'.
(streaming terrain, decoupled map textures, streamed POI icons).

**Goal.** The 3D view (and its top-down 2D mode) shows the same text the 2D map shows: place
names, peak names, road and trail names. The text must be readable at any heading, pitch and zoom,
positioned correctly on the terrain in both modes, and must not flicker. The user intends the
3D view's top-down mode to replace the current 2D map (which pans at about 1 fps), so in that
mode the text has to match the 2D map's quality, not merely be "good enough for 3D".

---

## 1. What already exists

**Data.** Every map tile the 3D view loads already carries its label candidates.
`TerrainDrapeLoader.GetTile` returns `List<LabelCandidate>` next to the pixels, from the shared
`DiskTileCache` or from a fresh render. `MapTileStreamer` receives them and throws them away.
So 3B/3C need no new data source.

`LabelCandidate` (MapRender.Shared/Label), all pixel values already multiplied by the tile render
scale (1.5 by default, so one tile is 384 "tile pixels" across):

| Field | Point | Line |
|---|---|---|
| Text, FaceName, Size, Fill, HaloFill, HaloRadius | yes | yes |
| X, Y | anchor, tile-local pixels (0..384) | - |
| WrapWidth, Vertical/Horizontal/JustifyAlignment | yes | - |
| Polyline | - | GLOBAL pixels at that zoom (tileX*384 + local) |
| PartVertexStarts | - | set by LineAssembler |
| MaxCharAngleDeltaDegrees, RepeatDistance, PerpendicularOffset | - | yes |
| Margin, DrawOrderIndex (collision priority, lower first) | yes | yes |

**2D engine** (`Modules/Labels/LabelModule.cs`, 2,069 lines). The parts worth reusing, all
tuned against real mapy.cz output:

- **Point labels:** `WrapText` (the real engine's line-break rule), `HorizontalAnchorOffset`
  / `VerticalAnchorOffset`.
- **Line labels:** `ComputeAnchorArcs` + `RepeatStepPixels` (repeat anchors per line part, the
  reverse-engineered `GenerateRepeatAnchors` rule), `PointAtArcLength`, the arc walk in
  `BuildCurvedInstance` (reading-direction flip, max-char-angle rejection, perpendicular offset,
  one collision box per glyph).
- **Identity and anti-flicker:** `StableLabelHash` from the world (not screen) position, a config
  hash that skips arbitration when nothing changed, and incumbency (last pass's winners are
  placed first).
- **Already portable (MapRender.Shared):** `CollisionIndex` (grid broadphase, rotated boxes,
  margins, repeat-distance rule), `LineAssembler` (joins a road's per-tile fragments),
  `GlyphAtlas` + `IGlyphRasterizer` (CPU glyph masks, per face/size/char, real kerning advances).
- **Phone platform:** `DirectWriteGlyphRasterizer` (the real bundled map fonts).

The 2D engine draws point labels as XAML TextBlocks in Segoe UI and curved labels as CPU glyph
blits into one bitmap. Neither drawing method carries over to Direct3D. The PLACEMENT logic does.

**3D side.** `TerrainRenderer` has screen projection (`ScreenRect`), a CPU terrain occlusion test
(`IsOccluded`), a dynamic-buffer billboard path (streamed POIs) and premultiplied/alpha blend
states. The old fixed-area `PlaceLabel` (from the removed drape) and `BuildPeakLabels`
(`LabelTextureFactory`, one Direct2D texture per label) only cover the start area.

---

## 2. Design

### 2.1 Screen-space text, world-space anchors

Text is never baked into the terrain texture. Baked text would be mirrored or upside down when
seen from the other side and would be cut at tile edges, so it fails "always readable".

Every label instead has a fixed **world anchor** (local metres + terrain height). Point labels
are upright screen-facing quads at the projected anchor. Line labels are glyphs laid out along the
road's PROJECTED (screen-space) polyline. This is the MapLibre/Mapbox approach for pitched maps,
and it makes the top-down mode behave exactly like the 2D map.

### 2.2 Two loops: a placement pass at ~4 Hz, a layout step every frame

| | Placement pass | Per-frame layout |
|---|---|---|
| Where | worker thread | UI thread |
| When | ~4 Hz while the camera moves; once more ~150 ms after it stops; on new label data | every frame |
| Input | camera snapshot (view-proj, eye, viewport), all eligible candidates | accepted set from the last pass, CURRENT camera |
| Does | eligibility, projection, layout, occlusion, collision, accept/reject | re-project anchors, re-lay-out accepted line labels, fades, vertex buffer |
| Cost | tens of ms (fine off-thread) | must stay under ~3 ms |

Why split: collision on every frame is too expensive on the 1020 and would itself cause flicker
(in perspective, screen-space collisions change continuously as the camera moves, unlike the 2D
map where they are pan-invariant). Layout on every frame is required, or text would slide off its
road between passes. Only the accept/reject decision is up to ~250 ms stale; positions never are.

### 2.3 Which tile's labels apply where (label LOD)

Labels come from the same tiles the map textures use, so their density matches the 2D map at the
equivalent scale. Far ground showing z10 tiles shows only big towns, near ground shows trail names.

Problem: an ancestor tile is resident for far blocks AND covers the near area, where a finer tile
is in use. Its labels would duplicate the fine tile's. **Rule:** a candidate from tile T is
eligible only if T is the finest IN-USE texture tile at the candidate's anchor position (for line
labels: at the instance's anchor arc point). "In use" = used by a drawn block this frame
(`MapTexEntry.LastUsedFrame`). The check is a few `_mapTex` lookups per candidate (zooms T.Z+1 ..
MaxZoom at that point), done in the UI-thread snapshot step.

When an area's texture switches zoom (z13 -> z15), its label set swaps. Identity across the swap:
match by `(text, kind)` + world distance under ~40 m (point) or by anchor arc point under ~60 m
(line), so the "same" label keeps its incumbency and opacity instead of fading out and in.

### 2.4 Anti-flicker rules (2D lessons + what perspective adds)

1. **World identity:** ids from the world anchor, never the screen position (2D #1).
2. **Incumbency:** last pass's winners are arbitrated first (2D #3).
3. **Incumbent margin bonus (new):** a newcomer needs +4 px extra clearance against incumbents.
   Perspective makes collisions drift as the camera moves; without a bonus, two labels just
   touching would take turns.
4. **Fades:** opacity eases to 1 (accepted) or 0 (rejected) over ~150 ms. A fading-out label is
   drawn but does not block anything.
5. **Occlusion hysteresis:** a label is hidden by terrain only after two consecutive passes
   say so; it reappears after one pass says visible.
6. **Reading direction hysteresis (line labels):** the flip decision only changes when the text
   would be more than ~10 degrees past vertical, so text running near-vertically on screen does
   not flip back and forth.
7. **Stable anchors (line labels):** repeat anchors come from `ComputeAnchorArcs` in that tile
   zoom's pixel space, per line part, then are converted to world points once. They never depend
   on the screen.

### 2.5 Occlusion

CPU, at placement time, using the existing `IsOccluded` ray test against the height source.
- Point label: anchor, lifted a few metres.
- Line instance: its anchor point and both text ends.

No GPU depth test for text: it would cut glyphs in half against a ridge, which looks worse
than whole-label hiding. Between passes an accepted label stays drawn for at most ~250 ms after it
goes behind a ridge, and fades out over ~150 ms.

### 2.6 Glyph rendering (shared by 3B and 3C)

- **Atlas:** one 2048x2048 B8G8R8A8 texture (16 MB). Per glyph cell: R = fill coverage, G = halo
  coverage (the fill mask dilated by the halo radius on the CPU, once per glyph). The glyph and its
  halo are then ONE quad drawn by one shader that composites halo colour under fill colour. The 2D
  engine draws 4 extra offset copies per glyph for the halo, which is 5x the quads.
- **Rasterising:** `GlyphAtlas` + the shared `DirectWriteGlyphRasterizer` instance, on the
  placement worker. Shelf packing. New cells are uploaded on the UI thread with
  `UpdateSubresource` on just that rectangle. When the atlas fills up: clear it and re-rasterise
  what is in use (one hitch, logged). Unlikely: about 6 faces x 10 sizes x 120 characters.
- **Size:** `label.Size` is in tile pixels at the render scale, which the 2D map shows 1:1 in DIPs.
  The swap chain is in physical pixels, so rasterise at `Size x RawPixelsPerViewPixel` (2.0 on
  the 1020?). Verify against a 2D map screenshot.
- **Drawing:** one dynamic vertex buffer per frame (position xy in pixels, uv, fill and halo
  colour, opacity), one draw call, alpha blend, no depth test, drawn after terrain and POI icons.
- **Crispness:** upright point-label quads snapped to whole pixels. Rotated glyphs use bilinear.

### 2.7 Collision with POI icons and peaks

One `CollisionIndex` per placement pass, in this order:
1. incumbents (any kind)
2. point labels by `DrawOrderIndex` (towns before villages before huts)
3. POI icons, nearest first (moved out of the current per-frame overlap test into this pass, so
   they get the same fades and hysteresis)
4. line labels by `DrawOrderIndex`

**Peaks:** the map tiles carry peak names (with altitude) as point labels, matching the 2D map.
If that is confirmed on the device, the `PeakFinder` labels and the startup POI lookup that names
them are removed. Otherwise `PeakFinder` peaks go in as extra point candidates.

**Route markers baked into the texture** (cycle shields, one-way arrows): `TileRenderer` reports
them as `MarkerPlacement` obstacles, but `DiskTileCache` does not store them. Not used in 3C.
Text may overlap a shield until a later pass adds them.

---

## 3. Code layout

**MapRender.Shared/Label/LabelLayout.cs (new, pure)** - moved out of LabelModule, behaviour
unchanged:
- `WrapText(text, wrapWidth, measureAdvance)`
- `AnchorOffset(horizontal, vertical, width, height)`
- `ComputeAnchorArcs(label, cum, totalLength, textLength, zoom)`, `RepeatStepPixels`
- `PointAtArcLength`, `NormalizeAngleDelta`, `StableLabelHash`
- `LayoutAlongPolyline(screenPts, cum, startArc, text, measureAdvance, lineHeight, maxAngleDelta,
  perpendicularOffset, reversed) -> glyph placements + boxes, or null`

LabelModule is changed to call these. The 2D map must look identical afterwards; checked on the
device before 3B goes further.

**MapyCzWpClientRT/Terrain3D:**

| File | Thread | Job |
|---|---|---|
| `MapTileStreamer.cs` (changed) | worker | delivers labels with each texture; converts them to world space |
| `LabelTile.cs` (new) | worker | one tile's candidates in world space: point anchors (x, z), line polylines (x, z per vertex) + their original tile-pixel polyline and part starts |
| `LabelPlacer.cs` (new) | worker | the placement pass (2.2), returns an immutable `PlacementResult` |
| `TextRenderer3D.cs` (new) | UI | atlas texture, per-frame layout, fades, vertex buffer, draw |
| `TerrainRenderer.cs` (changed) | UI | owns the above, snapshots the camera, eligibility check (2.3), removes old place/peak label code |

**Tile pixel to world:** `world = TileToLocal(z, tileX + px / 384, tileY + py / 384)` for point
anchors (tile-local) and `TileToLocal(z, gx / 384, gy / 384)` for polyline vertices (global).
Height from the height source, refreshed when the terrain under the label gets finer
(same scheme as streamed POIs).

---

## 4. Stage 3B: point labels

| Step | Work | Done when |
|---|---|---|
| 3B.0 | Extract `LabelLayout` into Shared (point + line helpers), LabelModule calls it | builds; 2D map looks identical on device |
| 3B.1 | MapTileStreamer keeps point labels, converts to world on its worker, stores them on the texture entry | log: per tile "N point labels" |
| 3B.2 | Glyph atlas (fill + halo channels), text shader, vertex buffer, upright multi-line layout with wrap + alignment, pixel snapping | a hard-coded test label renders crisp with halo |
| 3B.3 | `LabelPlacer` for point labels: snapshot, eligibility (2.3), projection, occlusion, collision with incumbency bonus, fades; POI icons moved into the same pass | log per pass: candidates / eligible / accepted / ms |
| 3B.4 | Peaks from map labels (or PeakFinder fallback), remove the old PlaceLabel/peak paths and the startup POI name lookup if unused | town and peak names everywhere the terrain streams |

**Gate (device):** names across the whole streamed area in 3D and in top-down mode; no flicker
while panning, zooming, rotating or tilting; placement pass under ~60 ms; frame cost up by at most
~3 ms; atlas use logged.

## 5. Stage 3C: line labels (roads, trails)

| Step | Work | Done when |
|---|---|---|
| 3C.1 | MapTileStreamer keeps line labels. Per pass: `LineAssembler` per zoom (polylines are only comparable within one zoom), `ComputeAnchorArcs` in tile-pixel space, anchor arc points converted to world | log: chains, anchors |
| 3C.2 | World polylines draped on terrain: vertices densified so no segment is longer than ~2 terrain cells at that zoom (a straight segment over a ridge would otherwise cut through it), heights re-sampled when the terrain under them gets finer | debug: draw a test road as a line, it sits on the ground |
| 3C.3 | Placement pass: cull chains by bounding box against the frustum, project, split at the near plane, lay out around each anchor in SCREEN space (text must fit in screen pixels, so distant foreshortened roads drop their names naturally), angle rule, reading direction with hysteresis, per-glyph boxes, occlusion, collision after point labels | log: instances tried / accepted / rejected by reason |
| 3C.4 | Per-frame layout for accepted instances: re-project the chain around the anchor, walk it with the current camera, glyph angle from the projected tangent; an instance whose layout fails this frame (too bent from this angle) fades out until the next pass | text stays glued to its road while orbiting |
| 3C.5 | Perf: cache projected chains per pass, cap instances (~60), skip chains whose screen length is under the text length before laying out | per-frame layout under ~2 ms |

**Gate (device):** road and trail names read correctly from every heading, in 3D and top-down;
they follow curves; no letters jitter while the camera moves; in top-down mode they look like
the 2D map.

---

## 6. Risks and open questions

1. **Font size units** (DIP vs physical pixels): settle with a side-by-side screenshot in 3B.2.
2. **Placement cost on the 1020** while tiles also render on the same two cores. Mitigation:
   drop the pass to 2 Hz while map tiles are rendering; cap candidates per pass.
3. **Atlas format:** B8G8R8A8 is safe on 9_3. R8G8 would halve the memory if 9_3 supports
   sampling it; not worth risking first.
4. **Label LOD swaps** (2.3) are the most likely flicker source left; the identity matching is
   the mitigation and needs device testing at zoom-band boundaries.
5. **House numbers at z16+** in tilted views: collision culls them, but they may crowd out more
   useful names. Possible filter: no labels below a minimum `Size` beyond ~2 km.
6. **2D LabelModule refactor (3B.0)** risks regressing a map the user is about to replace. Kept
   small and behaviour-identical; if it proves hard, 3D copies the helpers instead and the 2D map
   is left alone.
7. **Tapping labels** (place name -> place page): out of scope here, easy later since the
   placement result already has screen rectangles.

## 7. After 3C: what replacing the 2D map still needs

Not part of this plan, listed so nothing is forgotten: GPS position marker and accuracy circle,
route overlay (RouteModule), POI line overlay (metro lines), tap -> place page for POIs, the
backpack and search entry points, saved view position, and Stage 4 (memory budget from the real
app limit, byte-budgeted caches).
