# Vector tile renderer: structure and implementation plan

> **Canonical copy.** This file (`br4-research/RENDERER-PLAN.md`) is now the copy used for
> all future edits and lookups — the original lives at
> `C:\Users\user\.claude\plans\merry-questing-tome.md` but is no longer kept in sync.

## Status

- **Phase 0** (decoder: fix geomKind, implement the line/polygon readers) — **done**. Also
  turned out to be the root cause of the long-standing bitstream-desync bug from
  `BR4-FORMAT-SPEC.md` §10 item 1 — see that doc for the full resolution.
- **Phase 1** (style loading) — **done**. `MapRender.Shared/Style/*`, verified via
  `Br4Decoder.exe style` against the real `map_tourist.xml`.
- **Phase 2** (raster core) — **done**. `MapRender.Shared/Raster/*`, verified via
  `Br4Decoder.exe rastertest` (numeric checks: fill area, stroke width, dash length all
  matched analytic expectations).
- **Phase 3a** (tile renderer: polygon/line/circle, no sprites) — **done**. `MapRender.Shared/
  Render/*`, verified via `Br4Decoder.exe rendertile` (a real 2×2 stitched render with no
  seams). Also resolved the plan's own flagged open question empirically: `TileTransform`'s Y
  axis needs a flip relative to X (confirmed against real city coordinates — see
  `TileTransform.cs`'s doc comment for the numbers).
- **Phase 3b** (sprites: markers-with-spacing, polygon patterns) — **done**.
  `MapRender.Shared/Raster/{SpriteImage,SpriteBlitter,PatternFiller}.cs`,
  `Render/LineMarkerPlacer.cs`, `Style/SpriteKeyParser.cs`, `Platform/IImageDecoder.cs`, and
  `ITileStore` extended with `GetSpriteBytes`. Verified via `Br4Decoder.exe spritetest`
  against two real sprite assets found on disk (a flow-direction marker, a marsh pattern
  texture) — caught and fixed a real rotation bug this way (see `LineMarkerPlacer.cs`'s doc
  comment): the marker-direction offset was wrong by 90° until visual proof showed a
  due-east line's markers pointing south instead of east. `rendertile` re-run afterward shows
  real tick-mark sprites now drawing along real lines with no regressions elsewhere.
- **Phase 3c** (`MapRender.TestApp` — WPF virtualized tile-grid viewer, pulled forward from
  the old Phase 5) — **DONE and in active use** as this project's primary visual QA tool.
  Cross-zoom render cache + ancestor/descendant fallback synthesis (no-flicker zoom, missing-
  data degradation) built and directly caught three real bugs - see the Phase 3c section
  below for the full writeup.
- **Phase 4** — raster background layers (`<rl>` compositing, background-common/base)
  DONE and verified against real data. Plain hillshade's algorithm confirmed via wasm
  decompile (see the Phase 4 section and `BR4-FORMAT-SPEC.md` §11.4a); actual hillshade
  rendering moved to Phase 4b below.
- **Phase 4b** (real-time GPU hillshade + slope-color via SharpDX) — **DONE**: GPU pipeline
  bring-up, slope-color overlay, and viewer integration are all built and verified. `MapRender.D3D`
  shared project (shader, renderer, pixel conversion), SharpDX wired up via `PackageReference`
  in `Br4Decoder`/`MapRender.TestApp`, both hillshade and the 8-band slope-color overlay
  confirmed numerically (`Br4Decoder.exe hillshadetest`'s three outputs). Wired live into
  `MapRender.TestApp`'s actual tile-display path with real per-zoom constants (parsed from
  the style's `<rasterDataProcessors>`/`hillshadeAndSlopeLayer` definitions, previously
  fully skipped) and real geographic tile alignment - confirmed to render on the viewer's own
  default startup view, not just a hand-picked test tile. A real bug (elevation texture never
  cropped to its owning display tile's quadrant, causing repeated terrain/hard seams whenever
  one elevation tile covers several display tiles) was found and fixed via
  `ElevUvOffset`/`ElevUvScale`, verified numerically via a new `hillshadecroptest` command.
  Map rotation (`RotateTransform` on `MapCanvas`) plus a "Screen-relative light" toggle: Fixed
  mode rotates the already-shaded tile grid with no reshade (correct as-is); ScreenRelative
  reshades active tiles on rotate so the sun always appears to come from the same place on
  screen. Mouse-drag panning also now accounts for the current rotation angle (a raw
  screen-space drag delta doesn't equal a map-space pan once the canvas is rotated - was
  previously wrong, e.g. inverted at 180°). Explicitly NOT built: the ~5fps throttle for a
  continuous drag-to-rotate gesture (rotation here is only ever discrete ±15° button clicks,
  which already throttles itself) and true multi-tile GPU-texture residency (reshading reuses
  kept-around raw per-active-tile vector pixels instead, sidestepping the need for it - see
  the Phase 4b sections below). See those sections for the full writeup.
- **Phase 5** (WP8.1 platform hosting only — trimmed; the WPF pieces moved to 3c above) —
  not started.
- **Phase 6a** (upright text labels) — **DONE**: real `TextSymbolizer` parsing (verified
  exact against the real file's 2450/245 text/shield split), `LabelTemplate` per-feature
  label-string resolution, `TileRenderer` collecting `LabelCandidate`s (never baked into tile
  bitmaps), real bundled fonts via `WpfFontStore`, and rotation-aware screen-space positioning
  in `MapRender.TestApp`'s `PinCanvas` - verified with real screenshots (including at
  `rot=90°`).
- **Phase 6b** (halo, wrapping, real alignment) — **DONE**: fixes 3 of 4 real user-reported
  nitpicks against the Phase 6a screenshots (missing halo outline, no line-wrapping on long
  names, wrong anchor position). Real 8-offset-copy halo, native `TextWrapping`, and real
  `vertical-alignment`/`horizontal-alignment`-driven anchor offsets.
- **Phase 6c** (curved/line-following engine - road, bike-trail, hiking-trail names) —
  **feature-complete, PERFORMANCE WORK IN PROGRESS, not fully resolved.** Curving/reading-
  direction/rotation-flip all verified correct with real screenshots. But real use surfaced
  two genuine freezes (initial load, and continuous panning - both root-caused via
  instrumentation and fixed with a 150ms debounce around the label rebuild) and two more real
  perf problems found via the SAME instrumentation right after: 44,933 individual `TextBlock`
  elements / 3.4s for one rebuild (fixed - replaced with direct `DrawingContext.DrawText` into
  one composited `RenderTargetBitmap`, no per-glyph UIElement at all), and a still-open ~8x
  draw-call multiplier from the halo technique (50,722 actual `DrawText` calls for 6,223
  glyphs) plus an unexplained 1,070ms inside `RenderTargetBitmap.Render()` itself - full
  rebuild is still ~4.8s on a real dense area. The debounce fix also introduced a new,
  immediately-reported regression: the label overlay doesn't move at all during an active
  drag (stays at its pre-drag position until ~1-2s after mouse-up) - the plan's own
  "Performance" section already named the fix ("translate the existing overlay during active
  gestures") but it was never implemented. See the Phase 6 section's own "Phase 6c continued —
  real performance investigation" subsection for the full numbers and the honest remaining-
  work list - do not assume this is finished, re-read that section before continuing it.
- **Phase 6d, Stage A + Stage B1-B5 (the `CollisionIndex` itself, wired to both point and
  curved labels including repeat-distance suppression, PLUS cross-tile line assembly)** —
  **DONE**, verified with real numbers across two measurement passes: candidates all drawn
  715/325 → 169 point labels + 61 assembled road chains (from 546 point rejections + a
  325→61 fragment-merge collapse), rebuild time ~2,775ms → 661ms (collision) → **485ms**
  (+ assembly) in the same real dense-area test - fixes BOTH the 4th nitpick (too many house
  numbers) AND "a road name repeats once per tile it crosses", and is a real, substantial
  performance win throughout, not just a correctness fix. Cross-tile exactness was verified
  empirically first (`Br4Decoder.exe linestitchtest`: 0.000000m endpoint distance across a
  real adjacent-tile boundary) before building the merge logic on that assumption. **A real
  bug B5 introduced was found (real screenshot) and fixed same session**: winding assembled
  chains (a curving road, a river) could render UPSIDE DOWN, because the reading-direction
  flip used to be decided once for the whole chain's overall chord - now decided per repeat-
  instance, on that instance's own local sub-arc. **Confirmed fixed by the user.**

  **Session of 2026-08-28 - label engine substantially reworked against the real wasm. READ
  [`WASM-LABEL-PIPELINE.md`](WASM-LABEL-PIPELINE.md) BEFORE TOUCHING THIS AREA.** That document
  is the full, cited flow of how the real renderer decides what to draw, where, and what to
  skip (§0-§9), plus everything ported from it (§11-§14a). Written after two attempts to fix
  label flicker by local reasoning both failed - the lesson being that this subsystem's
  behaviour is architectural, not a matter of individual formulas. Summary of what is now done
  and **user-confirmed working**:
  - **Flicker (house numbers + road names appearing/disappearing while panning) - FIXED.**
    Three mechanisms ported from the real engine: collisions resolved in a **pan-invariant
    space** (was live screen space, so sub-pixel pan flipped borderline SAT pairs); a
    **config-hash short-circuit** (identical inputs redraw the previous accepted set, never
    re-arbitrate); and **incumbency** (last pass's winners sort ahead of newcomers). Verified
    with a scripted pan: three gestures -> three `REUSED` passes, byte-identical output.
  - **Line markers (route/bike icons) now participate in collision** (§12), and text **slides
    along its line** to clear them rather than being dropped (§12a) - the first version
    suppressed bike-route names entirely, which was worse than the overlap.
  - **Stage B6 repeat-step calibration - DONE in formula, empirical in one constant** (§13.1).
    Real formula `stepPixels = (textWidth + repeatDistance) * 2^(zoom - referenceZoom)`,
    `referenceZoom = min(20, roundUpTo4(zoom))`. `AnchorZoomOffset` (currently **2**) absorbs an
    unresolved zoom-numbering mismatch and **is the one knob to tune against real screenshots**:
    larger = sparser, each +1 doubles spacing.
  - **A lone label now centres on the whole street, not on one tile-part** (§13.2).
  - **Real line breaking ported** from `CComplexText::LayoutLines` (§13.3) - breaks at a space
    only when width *already* exceeds wrap-width, and at the *previous* space; never mid-word,
    never ellipsized. Fixes `zdravotní středisko` / `smuteční síň` (one line) and
    `Nanebevzetí Panny Marie` (two lines, not three + ellipsis).
  - **Anchor alignment inversion fixed** (§14): these style files use the Mapnik convention
    where the value says where the text SITS relative to the point, so `right` -> offset 0 and
    `bottom` -> offset 0. Both axes were backwards.
  - **A self-inflicted double-centring fixed** (§14a): setting `TextAlignment` without
    `MaxTextWidth` makes WPF centre each line about the origin, compounding with our own anchor
    offset. In WPF those two properties are a pair - setting either alone silently relocates
    text.

  **Still not built at all**: shields, `<format>` rich-text runs, `orientation="angle"`
  data-driven rotation, element pooling, and the real engine's **200 ms cross-fade** (§7) - the
  one anti-flicker mechanism deliberately not ported, so labels still pop when tiles genuinely
  arrive. See **"Phase 6d — real scope"** (§6d.1-6d.7) and **"Phase 6d/7 implementation plan"**
  (Stages A/B/C) below for the full design.
- **Phase 7** (POI pins, promoted from "Out of scope") — **not started; NO LONGER BLOCKED and
  next up.** Materially smaller than originally scoped: real `poi_multiset.xml` has zero
  textsymbolizers (icons only - POI text labels already come from `map_tourist.xml` and already
  render), real POI `.br4` tiles already decode with the existing decoder, and collision already
  exists. The icon mapping - previously believed to need a fresh HAR capture - **already exists
  in this repo**: `ParserTest/Poi/PoiIconCatalog` implements the live `poiicons` lookup, and the
  `.br4` attribute `2014561120` was confirmed to BE the POI typeId it keys on (see 6d.6 item 9
  for the evidence). See Stage C of the implementation plan below, plus the Phase 7 section.

`MapRender.Shared`, `Br4Decoder`, and `HikeMapy` all build clean as of Phase 3a (`Br4Decoder`
via `dotnet build`, `HikeMapy` via the real VS2015-era `MSBuild.exe`, producing an actual
`.xap`). `HikeMapy.csproj` now has a permanent `CscToolPath` override pointing at a newer
installed compiler for *new* code going forward (pure-syntax C#7+ features work through it;
anything needing a newer BCL type, like `ValueTuple`, does not — confirmed via `CS8179`).

---

## Context

The `.br4` BarrelV4 format is decoded (see `br4-research/BR4-FORMAT-SPEC.md`) and the
`typeId` namespace is confirmed to match `map_tourist.xml`'s `<m type="...">`. The next
step is turning decoded features into raster tiles the app can display.

Target: **one 256×256 ARGB raster per display tile, no text**, produced by pure pixel
functions over an `int[]` buffer so the same code compiles for **WP8.1 Silverlight** and
**desktop WPF**. Tiles are then placed in an axis-aligned grid, the whole grid is rotated,
and text/POI icons are drawn on top in screen space so they stay upright.

### Blocking finding: `geomKind` is mislabeled, and lines are undecoded

Cross-checking all 279 decoded `typeId`s against `map_tourist.xml` proves the geometry-kind
mapping in `GeometryDecoder`/`DataBlockReader` (and in the spec) is wrong:

| geomKind | current code | actual |
|---|---|---|
| 0 | `ReadPoint` | ✅ Point |
| 1 | `ReadMultiLine` | ❌ **Polygon** — 87 of 88 mapped typeIds get `polygonsymbolizer` / `polygonpattern` / `building` (`les`, `budovy`, `vodni-plochy`, `asfalt`, `hriste`, `skaly-plocha`) |
| 2 | throws "not implemented" | ❌ **Line** — every road, path, trail, railway, watercourse, power line |

In a typical z16 tile (`16-36060-22253.br4`): 14 of 21 item types are geomKind=2 and decode
to nothing. Their typeIds map to `ulice-fill`, `ulice-casing`, `cyklo`, `zeleznice`,
`vodni-toky`, `cesty-casing/fill`, `elektricke-vedeni` — and typeId 4665 is
`text_nazvy-ulic`, the **street names**. `linesymbolizer` is ~1550–1660 of the ~3100 draw
entries per zoom. So ~2/3 of tile content is currently invisible, and the line reader is a
hard prerequisite (Phase 0).

The existing `ReadMultiLine` already reads polygons correctly by accident (ring count +
per-ring vertex list is the same wire shape as line count + per-line vertices), so
geomKind=1 needs renaming, not rewriting.

**[Resolved in Phase 0 — see `BR4-FORMAT-SPEC.md` §6.6/§6.7 for the confirmed dispatch
(0=Point, 1=MultiPolygon, 2=MultiLine, read directly off the real WASM `br_table`, not
inferred) and §10 item 1 for how this turned out to be the desync bug's actual root cause.]**

### Other facts established from `wasm_styles_17_108_map_map_tourist.xml`

- Paint order is a **flat ordered list** of `<m symbolizerName type>` inside each
  `<mapping zoom="N">`. Render = walk that list, look up features by typeId. ~3100 entries
  per zoom, ~2600 distinct typeIds.
- `dataGrid` = displayZoom − 1, capped at 16. One `.br4` covers 2×2 display tiles
  (4×4 at z18, 8×8 at z19, 16×16 at z20).
- `hillshadeAndSlopeLayer` sits **after every vector entry** — terrain shading goes on top
  of the map, not behind it. Sources are `terrain-v1` 516×516 PNGs (512 + 2px overlap),
  dataZoom = displayZoom − 1 capped at **15**.
- Terrain encoding is confirmed by decoding `testbr4files/13-4540-2813.png` and
  `15-18048-11154.png`: **`elev_m = ((R<<16 | G<<8 | B) * 0.1) − 10000`** (gave 833/990/1280 m
  for the mountain tile, 273/284 m for the lowland tile). `precision="0.1"` in the style matches.
- Line styling needs: `stroke`, `stroke-width` (0.3–80), `stroke-opacity`, `stroke-linecap`
  (butt 5188 / round 2062), `stroke-linejoin` (round 4081 / miter 3169), `stroke-dasharray`
  (4051 of 7300), `stroke-offset` (4568 of 7300, parallel offset).
- `markerssymbolizer` splits cleanly: **828 of 840 at z18 have `spacing`** and apply to
  geomKind=2 line typeIds (one-way arrows, flow arrows, trail-route icons) — these follow
  the path and **must be baked into the tile**. Only ~11 have no `spacing` and sit on point
  typeIds — those are the upright POI-style icons, which belong to the overlay, not here.
- POI icons proper (restaurant, shop, bus stop) come from a *different* mapset
  (`poi/online/v7/*/*.br4` + `poi_multiset.xml`, its own type namespace) — out of scope here.
- The style file is 5.2 MB. A DOM parse (`XDocument`/`XmlSerializer`) is a memory problem on
  WP8.1, so parse with streaming `XmlReader` into purpose-built classes.

### Label text is fully resolvable — the attribute-name hashes are cracked

`<textsymbolizer>`/`<shieldsymbolizer>` carry their label text as an attribute-name
expression in the element *body*: `[name]`, `[text1]`, `[text2]`, `[addr]`, `[cyklotrasy]`,
`[name_red]`… There are only **64 distinct names in the whole style file**.

The `.br4` stores attributes keyed by a hash of the original name, which was never on the
wire (spec §5.1). Hashing those 64 names with **FNV-1 32-bit** (not FNV-1a) matches the
observed hashes exactly:

| name | FNV-1 | observed on |
|---|---|---|
| `addr` | 3740121000 | typeId 3582 / 9128 — house numbers ("23", "244", "ev.6") |
| `text2` | 540730906 | typeId 8617 `TURIST-WINTER-popisy-obycejne` — "skatepark" |

So label lookup is a solved problem: FNV-1 the bracket expression once at style-load time and
index the feature's attribute dictionary directly. This also retro-names the attribute
schema, which is worth writing back into `BR4-FORMAT-SPEC.md` §5.1.
- There are **no reference render PNGs** in the repo — every `.png` next to a `.br4` in
  `testbr4files/` is a terrain-v1 elevation tile, not a map render. Calibration references
  have to be captured (see Verification).

---

## Project structure

Per the chosen approach, a **Shared Project (`.shproj`)** holds all portable code; each
platform project references it and compiles the sources into itself.

```
MapRender.Shared/            (.shproj + .projitems — no platform types anywhere)
  Br4/                       moved from Br4Decoder: BitStream, TagDirectory, OuterContainer,
                             DataQTree, DataBlockReader, GeometryDecoder, AttributeDecoder,
                             AttributeValueDecoder, TileMath, Models, Br4Tile, Trace,
                             Br4FormatException                                    [DONE]
  Style/
    MapStyle.cs              background colour, raster layers, zoom mappings       [DONE]
    Symbolizer.cs            Line/Polygon/PolygonPattern/Circle/Building/Markers
                             (+ Text/Shield parsed to stubs so paint order stays intact) [DONE]
    StyleReader.cs           streaming XmlReader parse                             [DONE]
    ZoomMapping.cs           zoom -> dataGrid + ordered DrawEntry[] {typeId, Symbolizer} [DONE]
  Raster/
    PixelBuffer.cs           int[] premultiplied ARGB + width/height, Clear/Blend  [DONE]
    PathBuilder.cs           float contour accumulation in tile-pixel space        [DONE]
    ScanlineRasterizer.cs    AA coverage fill, non-zero + even-odd, clipped        [DONE]
    Stroker.cs               polyline -> fill contours (width, cap, join, offset)  [DONE]
    Dasher.cs                polyline + dasharray -> polylines                     [DONE]
    SpriteBlitter.cs         rotated/scaled RGBA sprite blit                       [DONE]
    PatternFiller.cs         tiled sprite masked by polygon coverage               [DONE]
    SpriteImage.cs           decoded-sprite data type (straight ARGB)              [DONE]
  Render/
    TileTransform.cs         tile-local metres -> display-tile pixels             [DONE]
    TileRenderer.cs          orchestrator (polygon/line/circle/markers/patterns)  [DONE - 3a+3b]
    LineMarkerPlacer.cs      markers with `spacing` along a line                   [DONE]
    Hillshade.cs             terrain-RGB -> shading, composited last               [Phase 4]
  Style/
    SpriteKeyParser.cs       imgSrc "key=" extraction + "scale(N)" transform parsing [DONE]
  Text/
    GlyphMetrics.cs          shared advance/bearing lookups (StbTrueTypeSharp-backed),
                             used by BOTH the rasterizer and the XAML label estimator
    GlyphCache.cs            (face,size,codepoint) -> alpha bitmap, via StbTrueTypeSharp's
                             own glyph bitmap rendering, LRU bounded
    FontStore.cs             face-name / fontset-name -> loaded font, via ITileStore
  Platform/
    IImageDecoder.cs         byte[] PNG -> int[] ARGB + size                       [DONE - interface only, real decoders are Phase 5]
    ITileStore.cs            fetch/cache bytes for br4 / terrain / sprite          [DONE - br4+sprite; terrain is Phase 4]
    IUprightLabelHost.cs     platform-specific: places/pools/positions native text elements
                             for the XAML label engine (Phase 6)

Br4Decoder/                  (existing net4.8 console) — references the .shproj,
                             keeps only Program.cs as the harness, PLUS growing verification
                             commands (debug/debugblock/style/rastertest/rendertile)   [DONE]
MapRender.TestApp/           (new WPF net4.8, or extend ParserTest) — WpfImageDecoder,
                             file-backed ITileStore, render preview + batch compare  [not started]
HikeMapy/                    (WP8.1 SL) — references the .shproj, adds SilverlightImageDecoder,
                             IsolatedStorage-backed ITileStore, and the new TileMapControl paths
                             [shproj reference wired up; nothing consumes it yet]
```

**C#6 constraint:** a shared project compiles into each target, and the WP8.1 Silverlight
target is C#6 **for existing/ported code**. These C#7 usages were de-sugared during the move
(see `BR4-FORMAT-SPEC.md`/session history for the full list — `is X p` patterns, `ValueTuple`
returns/fields replaced with plain named structs, a C#7 throw-expression, digit separators,
`Encoding.GetString`'s missing overload). **Since then**, `HikeMapy.csproj` has a permanent
`CscToolPath` override (guarded by `Exists()`) pointing at a newer installed compiler, so
*new* code added to `MapRender.Shared` can freely use modern pure-syntax C# (is-patterns,
`out var`, digit separators, expression bodies, etc.) — confirmed working end-to-end,
including a real `.xap` still packaging correctly through it. The one real limit: anything
needing a *newer BCL type* (`ValueTuple`, `record`, ...) still won't work, since the WP8.1
Silverlight reference assemblies themselves are unchanged — confirmed by testing a real
`(int,int)` tuple return, which failed with `CS8179`. So: modern syntax freely, new BCL types
never, for *new* code; existing already-de-sugared code was left alone, not rewritten.

**Font rasterization dependency:** `StbTrueTypeSharp` (NuGet, e.g. 1.24.6) targets `wpa81`
and `net45` directly — install via `packages.config` in `HikeMapy.csproj` and
`MapRender.TestApp.csproj` the same way `WriteableBitmapEx` is already referenced in
`HikeMapy.csproj`. It cannot be referenced from inside the `.shproj` itself (shared projects
carry no binary references of their own); `MapRender.Shared/Text/*.cs` just calls its API,
which is available because every project that pulls the shared source in also references the
package.

---

## Phase 0 — Decoder: fix geomKind, implement the line reader — **DONE**

1. Rename in `Models.cs` / `GeometryDecoder.cs` / `DataBlockReader.cs`:
   `GeomKind 1 = Polygon`, `2 = Line`. Rename `MultiLineGeometry` → `PolygonGeometry`
   (`Rings`), and point `case 1:` at the existing ring reader (currently `ReadMultiLine`,
   rename to `ReadPolygon`).
2. Trace `func9481` in the WASM decompilation (the function the spec calls
   `ReadMultiPolygon`) — it is the geomKind=2 reader. Expect a shape close to the ring
   reader: count + per-part vertex sequences with the same Fibonacci delta coding, possibly
   without the implicit ring closure. Implement as `ReadMultiLine` returning a new
   `MultiLineGeometry { List<List<LocalPoint>> Lines }`.
3. Verify: run `Br4Decoder.exe debug` over `hajveslezsku/**` and `testbr4files/`. Success
   looks like every geomKind=2 block decoding with no residual bytes, feature count roughly
   tripling from the current 9651, and typeIds 387/2356 (`ulice`), 10728 (`cesty`),
   8355 (`vodni-toky`), 4665 (`nazvy-ulic`) appearing with plausible in-tile coordinates.
4. Decoding street names out of typeId 4665 is the direct confirmation — that finally
   answers the long-open road-name question and closes spec §10 item 9.
5. Update `BR4-FORMAT-SPEC.md` §6.6/6.7/6.9 with the corrected kind mapping.

Determine empirically at this point: **ring orientation** for geomKind=1 (does the format
use CW exterior / CCW hole?). If orientation is not consistent, the rasterizer uses even-odd
winding for polygons, which gets holes right regardless.

**Actual outcome (see `BR4-FORMAT-SPEC.md` §6.6/§6.7/§10 for full detail):** the real dispatch
read directly off the WASM `br_table` is 0=Point, 1=MultiPolygon, 2=MultiLine — the *inverse*
of what this section originally guessed (1=Polygon needing a new `ReadPolygonRing` reader,
2=Line reusing the already-correct `ReadMultiLine`/`ReadLineString`). Corpus-wide result: 0
leaf-data failures across ~1690 files, 144,736 features / 989 typeIds (up from 9,651 / 279).
This also turned out to be the root cause of the previously-unsolved bitstream desync bug.
Ring orientation was never separately determined; even-odd fill is used in `TileRenderer` as
planned, sidestepping the question.

## Phase 1 — Style loading — **DONE**

- `StyleReader.Load(Stream)` with `XmlReader`: read `<background>`, the `<symbolizers>`
  catalog into `Dictionary<string, Symbolizer>`, and each `<mapping zoom>` into a
  `ZoomMapping { int DataGrid; DrawEntry[] Entries; }` preserving document order.
- `DrawEntry { int TypeId; Symbolizer Sym; }`. Build a per-zoom
  `Dictionary<int, int[]>` from typeId → indices into `Entries` so a tile's typeIds can be
  matched cheaply, but **iterate `Entries` in order** when drawing.
- Parse colours `#rrggbb` once into packed ARGB at load time; parse `dasharray` into
  `float[]`; keep Text/Shield as a `SkippedSymbolizer` so ordering is unaffected.
- Memory: keep only the zooms actually requested (lazy per-zoom parse, cached). On WP8.1 add
  an offline pre-compile step later if the streaming parse proves too slow — measure first.

**Actual outcome (see `BR4-FORMAT-SPEC.md` §11.6):** implemented essentially as planned, plus
a `RasterLayerDrawEntry` the plan's sketch hadn't accounted for (so `<rl>` references inside a
`<mapping>` keep their real draw-order position for Phase 4/5, instead of being silently
dropped). Verified via `Br4Decoder.exe style`: 11,698 symbolizers parsed with counts matching
the planning-phase analysis exactly, 89.2% real-decoded-typeId match rate (was 94.3%/279
typeIds before Phase 0 grew the corpus to 989). Caught one real bug via testing: the root
`<map maxZoom="19">` attribute is stale (a real `<mapping zoom="20">` exists) — `MapStyle`'s
min/max now come from the mappings actually parsed, not the declared attribute.

## Phase 2 — Raster core — **DONE**

**Drawing is our own code over an `int[]`, not a library.** WriteableBitmapEx 1.6.3 (already
referenced by `HikeMapy`) covers none of what a map renderer needs: no anti-aliased polygon
fill, no thick strokes with caps/joins, no dash patterns, no coverage masks (needed for
pattern fills and text halos), and its WP8 and WPF builds differ subtly enough that output
would not match across platforms. Its `DrawLineAa` is a good fit for the GPS track overlay
and **stays** where `TileMapControl.xaml.cs:134` already uses it — the map renderer just
doesn't build on it. Everything below writes into a plain `int[]` and only touches
`WriteableBitmap` at the final blit.

- `PixelBuffer`: `int[] Pixels` premultiplied ARGB, `int Width, Height`, plus an `int
  OriginX, OriginY` margin so geometry can be drawn slightly outside the 256×256 and cropped.
  Render at 256+2×M (M ≈ 48, half the largest stroke width) and crop on output.
- `ScanlineRasterizer`: sparse scanline with **4 vertical subsamples per row and exact
  horizontal coverage**. Per row: gather edge crossings for each sub-scanline, sort, walk
  spans accumulating into a `ushort[width]` coverage array, then blend the row with a solid
  colour. Deterministic, no floating-point cell bookkeeping, ~65k pixels/tile is cheap even
  on ARM. Supports non-zero and even-odd.
- `Stroker`: converts a polyline into contours filled with **non-zero winding**, which
  unions overlapping pieces for free and avoids all offset-curve math:
  - per segment → a rectangle quad
  - per interior vertex → round join (8–12 segment fan scaled to width) or miter wedge with a
    miter limit falling back to bevel
  - per end → nothing (butt) or a semicircle (round)
  - `stroke-offset` applied first by shifting each vertex along the averaged adjacent normal
- `Dasher`: walks the polyline by arc length emitting on/off runs from `float[] dasharray`.
- `SpriteBlitter` / `PatternFiller` for Phase 3b.

**Actual outcome:** implemented as planned, with one deliberate deviation — coverage
accumulates in `float[]`, not the sketched `ushort[]` fixed-point array (simpler, still exact
per sub-scanline, plenty precise at these tile sizes). Caught a real bug during
implementation: an early draft used a `(float,int)` ValueTuple in the rasterizer's crossing
list — exactly the BCL gap confirmed missing on WP8.1 Silverlight — replaced with a plain
struct before it shipped. Verified via `Br4Decoder.exe rastertest` against actual analytic
answers: fill area 2400.0/2400.0, stroke width 12.00/12.00, dash on-length 70.00/70.00 (7
runs, hand-derived from a `[10,5]` pattern over a 100px line) — all exact matches, plus a
visual PNG confirming clean joins/caps/dashes.

## Phase 3 — Tile renderer

`TileRenderer.Render(displayZ, displayX, displayY, MapStyle, ITileStore, IImageDecoder) → int[256*256]`

1. `mapping = style.Mappings[clamp(displayZ, 2, 20)]`; `D = mapping.DataGrid`.
2. Cover set: the data tiles at zoom `D` overlapping this display tile **plus a margin of M
   pixels**, so features clipped at a data-tile edge are drawn from both sides and seams
   close. Usually 1 tile, up to 4 near a data-tile corner.
3. Decode each via `Br4Tile.Load(bytes, D)` (cache the decoded feature lists — one decode
   serves up to 256 display tiles at z20).
4. `TileTransform` per (data tile, display tile) pair — pure scale + translate:
   `s = 256 * 2^(Z−D) / CGeoMath.TileSizeInMercatorsAtZoom(D)`,
   `ox = (dx * 2^(Z−D) − X) * 256`, likewise `oy`.
   **Verify the Y direction empirically on the first render** — `TileMath.TransformCoord` is
   a pure scale with no offset, so tile-local Y may or may not already increase downward. A
   vertical flip is the single most likely first-run bug.
5. Clear to `style.BackgroundColor` (`#f1f0e5`).
6. `foreach (entry in mapping.Entries)` → for each covering data tile, get features of
   `entry.TypeId`; skip if none; dispatch by symbolizer type:
   - **polygon** → rings → `PathBuilder` → rasterize with fill colour × `fill-opacity`
   - **line** → offset → dash → stroke → rasterize with `stroke` × `stroke-opacity`
   - **building** → same as polygon, plus the `shadow-angle`/`shadow-length` offset copy
     underneath
   - **circle** → filled disc at the point (ignore its placeholder `imgSrc`)
   - **markers with `spacing`** → `LineMarkerPlacer` walks the line, blits the sprite every
     `spacing` px, rotated to the tangent when `direction="auto"` (Phase 3b)
   - **polygonpattern** → coverage mask + tiled sprite (Phase 3b)
   - **text / shield / markers without `spacing`** → skip; collect into an
     `OverlayItems` list on the result so the future overlay layer can consume it without
     re-decoding
7. Crop the margin, return the 256×256 buffer.

Split 3a (polygon + line, no sprites) from 3b (sprites/patterns) — 3a alone already produces
a recognisable map, and 3b needs `ITileStore` to fetch `resf:///symbols?key=NAME` →
`wasm/styles/17/{v}/map/symbols/NAME.png`.

**Actual outcome, Phase 3a (`TileTransform.cs`/`TileRenderer.cs`) — DONE:**
`TileRenderer.Render(MapStyle, ITileStore, displayZ, displayX, displayY) → int[256*256]` —
dropped the `IImageDecoder` parameter for now since nothing in 3a decodes an image yet (added
when 3b actually needs it). **The Y-direction question this section flagged is resolved, and
the answer is a genuine flip, confirmed empirically, not assumed:** decoded real city-name
`Point` features from `testbr4files/7-68-43.br4` and cross-checked local Y against real known
latitude (Klatovy 49.40°N → Y=80412, up through Teplice 50.64°N → Y=296576) — local Y
increases *northward*, opposite the standard screen/tile convention; X checked out normal
against longitude. So `CTileMath`'s local origin is effectively each tile's south-west
corner. `TileTransform` flips Y in local-metres space before the zoom/offset scale — full
derivation and numbers in `TileTransform.cs`'s doc comment. Circle outlines are drawn as a
two-disc annulus rather than a true closed-loop stroke (103 uses, simplification noted in
code). `BuildingSymbolizer`'s shadow-angle convention (compass bearing, 0=north clockwise) is
an unverified assumption, flagged in code — only 3 of 11,698 symbolizers, not worth blocking
on. Verified via a new `Br4Decoder.exe rendertile` command: a real 2×2 grid of z17 display
tiles rendered from one real z16 data tile (z17's real `dataGrid` is 16, so this needed no
synthetic style override) through the actual style file, stitched into one PNG — a genuinely
coherent street map (roads with casing, a dashed line, green park polygons, a building) with
**no visible seams** across any of the four tile boundaries, confirming the transform math.

**Actual outcome, Phase 3b (sprites) — DONE:** `SpriteBlitter` (inverse-transform nearest-
neighbor sampling, rotate+scale about the sprite's own centre), `PatternFiller` (shares
`ScanlineRasterizer`'s exact-coverage scanline core via a new internal `RasterizeRows`, so a
pattern-filled polygon edge gets the same AA a solid fill would), `LineMarkerPlacer` (arc-
length walk placing a marker every `spacing` px, rotated to the local tangent when
`direction="auto"`), `SpriteKeyParser` (imgSrc `key=` extraction, `"scale(N)"` transform
parsing), `IImageDecoder` (interface only - real platform decoders are Phase 5), and
`ITileStore.GetSpriteBytes`. `TileRenderer.Render` gained the `IImageDecoder` parameter the
plan originally sketched, with a per-call sprite cache (cross-call caching is a Phase 5
hosting concern, same as it already is for decoded `.br4` tiles).

Verified via a new `Br4Decoder.exe spritetest` against two **real** sprite assets pulled off
disk rather than depending on one specific `.br4` tile happening to reference sprites at the
same zoom as the geometry test tile: `smer-toku-z-linie-*.png` (a real flow-direction marker)
and `bazina-*.png` (a real marsh polygon-pattern texture). **Caught and fixed a real bug this
way**: the initial rotation formula assumed sprite artwork is authored pointing "up" (needing
a +90° correction to align with a line's tangent), matching a common compass-needle-icon
convention - but the real `smer-toku-z-linie` sprite is authored pointing right/east already,
so that +90° was wrong. Visual proof made this obvious immediately: a due-east horizontal
test line's markers came out pointing south instead of east. Fixed by dropping the offset
entirely (`LineMarkerPlacer.cs`'s doc comment has the full before/after). Re-ran `rendertile`
afterward with sprites wired in - real tick-mark sprites now visibly draw along real lines in
the actual corpus with no regressions to the Phase 3a geometry.

## Phase 3c — `MapRender.TestApp`: WPF tile-grid viewer

**Why this exists / why it's here and not later:** Phase 3a/3b verification so far has been
single-tile or 2×2-stitched PNGs dumped by `Br4Decoder.exe rendertile`/`spritetest`. Good for
catching structural bugs (and did — the Y-flip, the marker-rotation bug), bad for judging
overall visual quality across a real area. Pulled forward ahead of hillshade/text/POI at the
user's request, specifically built as a real interactive viewport (pan-to-load, virtualized)
rather than a one-shot batch dump — their reasoning: "Silverlight and WPF are very similar,"
so building the real tile-hosting/virtualization logic now means it carries into the actual
Phase 5 WP8.1 host later instead of being thrown away. This absorbs the WPF-specific slice of
what was originally Phase 5 (see that section's trimmed scope below).

**New project**, old-style csproj (net4.8, `OutputType=WinExe`, `PresentationCore`/
`PresentationFramework`/`WindowsBase` references) mirroring `ParserTest.csproj`'s shape, added
to `HikeMapy.sln`, referencing `MapRender.Shared` via the same `<Import Project="..\
MapRender.Shared\MapRender.Shared.projitems" Label="Shared" Condition="Exists(...)" />`
pattern `Br4Decoder.csproj`/`HikeMapy.csproj` already use. Deliberately a fresh project, not
an extension of `ParserTest` (that's an unrelated FRPC/POI protocol-testing tool) — this app
is expected to keep growing (hillshade toggle in Phase 4, label toggle in Phase 6, POI-pin
toggle in Phase 7).

**Port the virtualization pattern from `TileMapControl.xaml.cs`, not reinvent it** — it
already solves exactly this problem for the existing raster tiles:
- `UpdateTiles()` (`TileMapControl.xaml.cs:265-356`): given a center + zoom, computes the
  visible tile-key range, adds `Image` elements (positioned via `Canvas.SetLeft`/`SetTop`)
  for newly-visible tiles not already in `_activeTiles`, removes elements for tiles that
  scrolled out of view via `.Except()` diffing against the dictionary.
- `LoadTile`/`DisplayTile` (`:358-410`): per-tile fetch+decode+display, off the UI thread,
  marshaled back via `Dispatcher.BeginInvoke` (WPF has the same `Dispatcher.BeginInvoke` API —
  this is the concrete case where "WPF and Silverlight are very similar" pays off directly).

**What's different from `TileMapControl`, concretely:**
- Tile source: `TileRenderer.Render(style, tileStore, imageDecoder, z, x, y)` (Phase 3a/3b,
  already built) instead of an HTTP raster-tile fetch.
- Pan input: mouse-drag (`MouseDown` capture + `MouseMove` delta + `MouseUp` release) instead
  of touch manipulation events — no pinch-zoom needed, a zoom stepper (mouse wheel or +/-
  buttons cycling integer zoom levels) is enough for a desktop dev tool.
- No GPS track overlay, no user-location marker — not relevant to this tool.

**New supporting files in `MapRender.TestApp`** (platform-specific, NOT in `MapRender.Shared`):
- `WpfImageDecoder.cs` (`IImageDecoder`) — WPF's `PngBitmapDecoder`/`BitmapSource` instead of
  `Br4Decoder`'s test-only GDI+ `GdiImageDecoder`. Real, reusable Phase 5 work, not a
  throwaway — build it properly.
- `FileTileStore.cs` (`ITileStore`) — same file-lookup pattern as `Br4Decoder`'s private
  `FileTileStore` (searches `hajveslezsku`/`testbr4files` for `"{zoom}-{x}-{y}.br4"` /
  `"{key}.png"`). Minor known duplication with `Br4Decoder.Program.cs`'s private copy —
  acceptable for now, not worth extracting to a shared test-utility project yet.
- `MainWindow.xaml(.cs)` — the ported viewport/canvas/pan/zoom logic described above.

**Default view**: start centered on the real corpus's densest known area rather than blank
background — z16 data tiles span x∈[36056,36071], y∈[22250,22260] on disk (316 real files,
by far the densest zoom available). Default display zoom **17** (real `dataGrid` for z17 is
16, confirmed in §11.3/`BR4-FORMAT-SPEC.md` §11.3), centered at display tile
≈(2×36063, 2×22255). A simple zoom selector lets the user explore the other zooms with data
(2,3,5,6,7,11,14,15,16 per the real file histogram) once they've looked around z17.

Because rendering is virtualized/on-demand (not a pre-scan), no "enumerate available tiles"
step is needed — `TileRenderer`/`ITileStore` already handle a missing data tile gracefully
(background-only), so panning into an area with no local `.br4` files just shows background,
exactly as intended.

**Verification (pre-execution plan):** launches showing real content (not blank) at the
default z17 view; panning away from the known-data area shows background only, no crash
(confirms the "missing tile = graceful fallback" contract holds under interactive panning,
not just synchronous batch calls); panning back redisplays cached tiles without a visible
re-render delay, and far-scrolled tiles get evicted (spot-check memory over a long pan
session, not a hard automated test yet); the zoom selector actually changes which real data
renders (spot check at least one other real zoom, e.g. z6 or z11).

### Phase 3c — actual outcome: built, plus three real bugs it directly caught

`MapRender.TestApp` is built and running (mouse-drag pan, wheel/button zoom, requested
default start location `18.0940104,49.8979794`). Went well beyond the pre-execution plan
above once actually used for visual QA - real problems surfaced immediately that no
single-tile/2×2-stitched PNG (Phase 3a/3b's verification method) could have caught:

**No-flicker zoom + general missing-data fallback, unified into one mechanism.** Originally
planned as a dual-canvas scale-transform trick (old tiles visually enlarged/shrunk while new
ones load); implemented instead as a **persistent cross-zoom render cache**
(`_renderCache: Dictionary<string,int[]>`, keyed `z_x_y`, independent of what's currently
displayed, FIFO-capped at 400 tiles) plus `BuildFallback(z,x,y)`, which synthesizes a
same-size (256×256) approximation from a cached **ancestor** (coarser cached zoom, crop +
nearest-upscale, up to 8 levels) or cached **descendants** (finer cached zoom, composited +
nearest-downsample into one buffer, up to 3 levels/64 children) before the real render
finishes. This single mechanism does double duty: it's what makes zooming instant (old-zoom
content approximates the new zoom immediately from cache), and it's the *general*
missing-data fallback the user explicitly asked for reusability on later ("useful for the
phone app when there's no signal, approximate from whatever zoom IS cached/downloaded").
Never allocates more than one 256×256 buffer even when downsampling many fine-zoom tiles
into one coarse approximation, per an explicit memory-usage request.

**Real bug #1 (Stroker winding-sign) - found via this viewer, not caught by any earlier
single-tile test.** Zoomed-out real-area renders showed background-coloured circular holes
punched through roads and rivers, at regular intervals along the line. Root cause: `Stroker`
emits many small independent convex contours (segment quads, round-join discs, caps, miter/
bevel triangles) that `ScanlineRasterizer` unions via non-zero winding - correct **only if
every contour has the same winding sign**. Segment quads always have one consistent sign (a
direct consequence of the normal being defined relative to segment direction, not absolute
`(x,y)`); the round-join discs, caps, and join triangles were each built independently and
did NOT reliably match it - confirmed by direct shoelace-formula calculation. Wherever an
oppositely-signed contour overlapped a quad, the winding summed to exactly 0 → treated as
"outside" → a hole, precisely at every round join. Fixed with an `AddWithConsistentWinding`
helper in `Stroker.cs` that computes each contour's signed area and reverses it if it
doesn't match the quads' (empirically negative) sign - correctness no longer depends on
manually getting each case's chirality right.

**Real bug #2 (offset formulas ignored) - found via the same viewer, comparing against real
mapy.cz screenshots.** Multiple hiking-trail-marker lines that mapy.cz renders as parallel
offset ribbons (so overlapping routes don't stack) rendered centered on/stacked under their
road instead. Root cause: `LineSymbolizer`/`MarkersSymbolizer`'s `offset` attribute is
frequently a **linear formula over per-feature attributes**, not a plain number (e.g.
`offset="-0.25*cerna_naucna - ... - 4.75"` - full grammar and variable vocabulary in
`BR4-FORMAT-SPEC.md` §12.6), and `StyleReader` was parsing it with a plain-float parser that
silently returned 0 for any formula string. Fixed with a new `OffsetExpression` type
(parses the formula, hashes each variable name with the already-confirmed FNV-1 32-bit
algorithm, evaluates against each feature's own decoded attributes at draw time) - offset is
now evaluated **per feature**, not cached per symbolizer instance.

**Real bug #3 (wrong file picked for same-named tiles) - found investigating why a freshly
downloaded z16-zoom HAR's data rendered as an empty (but "successful") tile.** The real
corpus has two *different* `.br4` files sharing the identical filename
(`15-18030-11127.br4`) under `poi/online/v7/3/` (a completely different mapset/type
namespace - Phase 7 territory) and `wasm/tiles/17/` (the real map-tourist data).
`FileTileStore`'s recursive-by-filename search picked whichever came first, sometimes the
POI file - which decodes fine (valid bytes, valid features, so `hasData=true`) but has none
of `map_tourist.xml`'s typeIds, so nothing ever drew: a "successful" render that's silently
empty. This is also what motivated adding `hasData` as an explicit `TileRenderer.Render`
out-param in the first place - it's what let this bug's symptom (empty-but-successful,
distinct from genuinely-no-data) be diagnosed via `Br4Decoder.exe rendercheck` rather than
guessed at. Fixed by preferring a match under the `/wasm/tiles/` path segment in both
`FileTileStore` implementations (`Br4Decoder`'s and `MapRender.TestApp`'s).

All three were caught specifically *because* the viewer existed and got used for real visual
QA over a real area - exactly the reason it was pulled forward ahead of hillshade/text/POI
in the first place.

## Phase 4 — Raster background layers — **DONE** (hillshade moved to Phase 4b, GPU-only)

`<rl>` entries (previously skipped entirely) now resolve through a new
`RasterLayer`/`RasterLayerSource` model (root-level `<rasterLayer name>`/
`<source zoom dataZoom type path>`, parsed by `StyleReader`) and
`ITileStore.GetRasterLayerBytes(path, zoom, x, y)`, drawn in-place by `TileRenderer.
DrawRasterLayer` at their real paint-order position. Only `type="resf"` sources are drawn
(bundled/offline-fetchable); `type="online"` sources are skipped with no special-casing
needed — this is what naturally separates background-common (z2-6, 1:1 zoom match, 512px
"@2x" tile downscaled to 256) and background-base (z7-20, always sourced from a single
coarse z5 tile, cropped+upscaled) from hillshadeAndSlopeLayer/panoLayer/katastr/overlay
(all `type="online"`, i.e. hillshade naturally stayed out of scope here). One shared
nearest-neighbor crop/scale formula handles both the downscale and the upscale case via
float math (no divide-by-zero at extreme zoom differences). Verified against real data via
`Br4Decoder.exe rendercheck <z> <x> <y>` at z3/z6 — full-color terrain/landcover basemap
with vector country borders/rivers on top, 100% tile coverage where it was previously flat
background colour. Also fixed a latent `hasData` bug this surfaced: a z2 tile is *entirely*
raster-layer entries with zero vector `<m>` entries, so treating "no vector data tiles
found" as the only "real content" signal was wrong — `TileRenderer.Render`'s `hasData`
out-param now also considers a successfully-drawn raster background as real content.

**Hillshade itself is deliberately NOT implemented here.** Original plan had a CPU pass as
this phase's other half, with GPU real-time relighting as a later optional Phase 4b - after
discussion, that got inverted on purpose: the GPU version is the *only* shipped
implementation (see Phase 4b below), since it's genuinely cross-platform (the same HLSL
shader runs on the phone and in `MapRender.TestApp`) and a separate CPU C# implementation
would just be code that never ships, once the GPU path exists. The one cost of skipping
CPU entirely - no computed reference to catch a wrong-sign light vector or a flipped
gradient axis before it's on-device - is accepted; validate the shader by eye against real
terrain (ridges/valleys must read correctly, flipping the light 180° must visibly invert
them) instead of a numeric diff.

The full algorithm is no longer guesswork regardless of which side implements it -
confirmed directly from the wasm decompile (`wasm decomp files\
release-sym-v1.13.11-lib-maps-mt.dcmp`, a symbol-recovered wasm-decompile output with real
C++ names) plus an embedded, fully-commented GLSL shader source string found verbatim in
the binary. Full writeup: `BR4-FORMAT-SPEC.md` §11.4a. Kept here as the direct reference for
writing `Hillshade.hlsl` in Phase 4b - every constant/formula below goes into the shader
verbatim, nothing is CPU-specific about it:

- Terrain tile zoom `Dt = min(displayZ − 1, 15)`; fetch `terrain-v1/{Dt}-{x}-{y}.png`.
- Elevation from the confirmed formula (byte-for-byte match against
  `CHeightMap::CHeightMap`'s decompiled constructor):
  `elev_m = ((R<<16 | G<<8 | B) * precision) − 10000`, where `precision` is the style's
  own `<hillshadeAndSlope precision="0.1">` attribute (only `-10000` is a hardcoded
  constant). The 516×516 image is a 512 grid with a 2px border, so grid pixel (i,j) is
  image pixel (i+2, j+2) and the border supplies the gradient at the edges.
- Per pixel: Sobel-gradient the elevation grid into `(dx, dy)`, scale by
  `metersPerPixel(Dt, lat)` and the zoom's `shade-zFactor`, normalize into a unit
  `normal = (dx·zFactor, dy·zFactor, cellSize)` (matches `CHeightMap::GetNormalAt_1`
  exactly — real mapy.cz bakes this into an intermediate normal-map PNG and re-shades
  from it every frame on the GPU; this project's one-shot-per-tile shader can skip that
  intermediate and go straight from elevation to final alpha in one pass, same as a CPU
  version would have).
- **Sun direction — confirmed exact** (was a placeholder guess before): packed as a
  literal i64 in the real constructor,
  `L = (-0.57735, 0.57735, 0.57735) = (-1,1,1)/sqrt(3)` — azimuth **315° (NW)** as
  guessed, but altitude **≈35.26°** (`asin(1/sqrt(3))`), NOT 45°. This is the shader's
  *default* `sunDirection` constant - Phase 4b's whole point is making this liveeditable.
- **Alpha ramp — confirmed exact**, straight from the GLSL source (`normalToHillshadeAlpha`):
  ```
  diffuseDot = (1 - dot(normal, L)) / 2
  reflectVector = 2*normal.z*normal + (0,0,-1)
  specularDot = 1 - clamp(dot(normal, reflectVector), 0, 1)^5
  finalFactor = diffuseDot * specularDot
  // split at finalFactor==0.5, linear ramp each side:
  alpha = finalFactor<=0.5
    ? lerp(0,            centerOpacity, clamp(finalFactor/0.5, 0,1))
    : lerp(centerOpacity, maxOpacity,    clamp((finalFactor-0.5)/0.5, 0,1))
  ```
  `minOpacity` is always exactly 0 (hardcoded in the real code, no style attribute for
  it); `centerOpacity`/`maxOpacity` are the style's own `center-opacity`/`max-opacity`.
  Composite this alpha (black) over the vector-tile texture the shader samples (see Phase
  4b's `VectorTileTexture` input).
- **Slope-color** (the separate `[hillslope]` steepness-band overlay, §11.4a) was out of
  scope for this CPU-algorithm-writeup pass, but IS now implemented in the Phase 4b shader
  below (see that section) — the confirmed 8-band lookup mechanism composited with a
  placeholder palette, since the real `mat_slopeKeys`/`mat_slopeColors` values were never
  located.

### Phase 4b — Real-time GPU hillshade via SharpDX (DONE — bring-up, slope-color, and viewer integration all complete; see "Phase 4b continued" further down for the viewer-wiring/rotation writeup)

Implements the shading math above as a GPU shader via **SharpDX**. Blocks nothing else —
Phase 5/6/7 all proceed independent of whether this is finished, they simply won't have
hillshade until it is.

**Why GPU/SharpDX at all — platform research backing this decision (confirmed via searches,
not assumed):**
- **WP8.1 Silverlight (the app model `HikeMapy` actually is - `System.Windows.*`,
  `SilverlightVersion` in the csproj) has NO custom pixel shader support, full stop.**
  Microsoft's own docs: *"In Silverlight for Windows Phone, custom pixel shaders are not
  supported, so the PixelShader type is not supported."* The `ShaderEffect`/`PixelShader`
  API surface exists (inherited from desktop Silverlight/WPF) but is non-functional on the
  phone - even the two *built-in* GPU effects desktop Silverlight ships (`BlurEffect`,
  `DropShadowEffect`) were cut on WP. So there is no `UIElement.Effect` GPU path available
  to this app at all - the only way to get a custom shader running is native Direct3D
  interop, which is a bigger step than "use a WPF-style effect," but not an optional one.
- **The real interop path is `DrawingSurface`/`DrawingSurfaceBackgroundGrid`** - real
  WP8/8.1 Silverlight XAML elements built specifically so a Silverlight app can host
  Direct3D content without switching to the separate WinRT/XAML+Direct3D "Windows Phone
  Store app" model. (Ultimately not used in the design below - see the readback-architecture
  decision above - but confirms Direct3D-in-a-Silverlight-app was always a legitimate,
  first-party-supported thing to attempt, not a hack.)
- **SharpDX confirmed to target WP8.1 Silverlight specifically** (its own docs list it as a
  supported target), which is what avoids needing a hand-written native C++/CX component -
  the "officially documented" WP8 pattern is a native C++/CX Windows Phone Runtime component
  implementing the `DrawingSurface` content-provider interfaces natively; SharpDX (or a
  community wrapper like `SharpDX.SimpleInitializer`) lets that same interop be written in
  plain C# instead, at the cost of depending on an unmaintained-since-~2019 library - judged
  an acceptable tradeoff specifically because the target platform (WP8.1) is *also*
  permanently frozen, so "unmaintained but working" isn't the liability it would be for an
  actively-developed target.
- **Feature level 9_3 is a uniform floor for the whole platform generation, not a spread.**
  Checked directly rather than assumed: Microsoft's WP8 dev docs state all WP8 devices
  uniformly expose feature level 9_3 to apps (a driver-model floor Microsoft set for the
  platform, not a hardware capability difference between phones) - no documented WP8/8.1
  device exposes 10_0/11_0 to apps (the WP8 *emulator* can reach FL11 via the WARP software
  rasterizer, but that's emulator-only, not representative of real hardware). So
  `ps_4_0_level_9_3`/`vs_4_0_level_9_3` isn't a conservative choice, it's the only shader
  target that exists on this platform.
- **SharpDX vs. hand-written native C++/CX, the actual comparison that decided this:**
  shader source (HLSL) is shared either way; native C++/CX shares *none* of the actual
  device/resource/draw-call code with the desktop viewer (written twice, in two languages);
  SharpDX shares essentially all of it (`MapRender.D3D`, one shared project, proven working
  identically on desktop already). Given this project has stayed all-C# throughout and
  `MapRender.TestApp` exists specifically to be a genuine reference for what the phone will
  render (not a parallel reimplementation that can drift), SharpDX was the clear fit.

**Architecture decision, settled after discussion (superseding the original sketch below
this paragraph in the doc's edit history): readback, not a live GPU-resident surface.**
Originally planned as `D3DImage`/`DrawingSurface`-hosted (the render stays on the GPU,
presented directly, zero CPU involvement per frame) - reconsidered once the real usage
pattern was worked through:
- The GPU render is read back to CPU (`CopyResource` to a staging texture, `Map`, copy out
  as a plain `int[]`) and handed to the **exact same** `WriteableBitmap`/`Image`/tile-cache
  path every CPU-rendered tile already uses (Phase 3c). This is simpler than either
  `D3DImage`'s shared-texture trick or `DrawingSurface`'s COM content-provider interop by a
  wide margin, and it means a GPU-shaded tile fits through the existing `_renderCache`/
  ancestor-descendant fallback system **unmodified** - the exact wrinkle the original
  live-surface design would have needed a bespoke workaround for.
- The concern that killed the live-surface plan wasn't relevant after all: reshading only
  ever needs to happen a few times a second (throttled - see below), not every frame, so
  the readback's cost (a small, infrequent GPU/CPU sync) never approaches what it would cost
  done 60 times a second, which is the case that actually would have justified the
  live-surface complexity.
- `IRenderSurfaceHost`, `WpfD3DHost`'s `D3DImage` shared-texture trick, `PhoneD3DHost`'s
  `DrawingSurface`/`DrawingSurfaceBackgroundGrid` interop, and the whole "which of the two
  WP8.1 hosting APIs, and why" compositing-order analysis are **dropped** - none of it is
  needed once the result goes back through the CPU. All that's left platform-specific is
  creating a `SharpDX.Direct3D11.Device` (feature level 9_3 explicitly requested on both
  platforms, so the desktop viewer stays a trustworthy reference for the phone) - genuinely
  small, and largely identical code either way.
- **Rejected alternative, considered and explicitly not worth it: have the GPU render/
  rotate/tile the whole viewport and hand over one big pre-composited (with overscan)
  image, instead of per-tile shading.** Three reasons: (1) WPF/Silverlight's own `Canvas`+
  `RotateTransform` compositing is already GPU-accelerated by the platform compositor -
  reimplementing tile mosaicking/rotation in our own shader wins nothing there, it's the
  same GPU work happening one layer lower for no benefit; (2) it would need every visible
  vector tile as a shader input and stitched/rotated in D3D, undoing the "hillshade baked
  directly into one tile's own texture" simplicity below; (3) the overscan-for-cheap-panning
  benefit it was chasing is already what the Phase 3c tile-grid cache provides - many small
  cached tiles extending past the viewport edges, not one big cached image, same practical
  result, already built.

**Light mode - a user-facing toggle, and it changes how often reshading actually happens:**
- **Fixed / world-relative (mapy.cz's own default)** - the confirmed sun vector stays fixed
  relative to the map, not the screen. Rotating the viewport needs **zero reshading at
  all**: rotating an already-shaded tile image is geometrically identical to shading from a
  rotated view (no perspective involved), so the existing Phase 5 "rotate the whole tile
  grid" `RotateTransform` handles it for free, at whatever frame rate rotation itself runs
  (uncapped, or ~30fps - independent of anything below). The shader runs once per tile load,
  same as every other layer.
- **Screen-relative ("always top-right", an intentional 3D-effect option)** - the sun vector
  is rotated opposite the current heading (`SunDirection = Rotate(baseSunDirection,
  -heading)`, a trivial per-frame vector rotation, not the expensive part) before each
  reshade. This DOES need periodic reshading while heading is actively changing - real
  terrain-relative light direction genuinely changes as the view turns, so no transform
  trick substitutes for it. Throttled to **~5fps (a ~200ms interval), and only while heading
  has actually changed since the last reshade** - imperceptible for a pure lighting change,
  per direct user testing/judgement call, and cheap enough on a small readback that it won't
  stall the render pipeline the way doing this every frame would have. The tile-grid
  rotation transform keeps running at full rate regardless; only the underlying shaded
  texture lags up to ~200ms behind during an active turn.
- Worth a deliberate look, not a silent default: screen-relative lighting works against the
  "light comes from above" visual prior most hillshade (including mapy.cz's own) relies on
  for terrain to read correctly - a slope can appear to flip from ridge to valley as heading
  changes. Real, intentional tradeoff for the effect, not a bug - keep it off by default,
  on as an explicit setting.

**Project structure - `MapRender.D3D`, an .shproj/.projitems shared project (no platform
types, no SharpDX-package-specific binary references of its own - every project that pulls
this source in supplies its own matching SharpDX NuGet packages, same reasoning as
StbTrueTypeSharp in Phase 6) - built and verified, current contents:**

```
MapRender.D3D/
  Shaders/HillshadeShaderSource.cs   Hillshade.hlsl's text as a C# string constant -
                                     fullscreen-quad (real 6-vertex quad + vertex buffer,
                                     NOT the usual SV_VertexID trick - confirmed the offline
                                     compiler rejects SV_VertexID at vs_4_0_level_9_3, error
                                     X4555, unlike full SM4/5 profiles) plus the confirmed
                                     pixel shader (elevation decode -> Sobel normal ->
                                     diffuseDot/specularDot/finalFactor -> alpha ramp ->
                                     blend over the sampled vector-tile texture)
  HillshadeConstants.cs              [StructLayout] cbuffer-matching struct (48 bytes):
                                     SunDirection+ShadeZFactor, Precision/CenterOpacity/
                                     MaxOpacity/CellSizeMeters, ElevTexelSize+padding -
                                     Default(w,h) gives the confirmed sun vector + a
                                     has_15-ish placeholder zoom preset
  HillshadeRenderer.cs               owns compiled shaders/sampler/constant buffer/quad
                                     vertex buffer; LoadTile(elev dims+RGBA, vector dims+
                                     RGBA) (re)creates the two input textures;
                                     Render(RenderTargetView, w, h) issues the draw call
                                     against whatever target the caller supplies - doesn't
                                     create the Device itself (that's the one remaining
                                     per-platform bit, and it's small)
  PixelConversion.cs                 SpriteImage / TileRenderer.Render's premultiplied-ARGB
                                     int[] -> tightly-packed RGBA bytes (what a
                                     Format.R8G8B8A8_UNorm Texture2D wants) - the
                                     premultiplied-vs-straight distinction isn't
                                     alpha-corrected, flagged rather than silently assumed
                                     fine (a real tile is overwhelmingly alpha=255 by the
                                     time it's finished, so it doesn't matter in practice)
```

**Verified via `Br4Decoder.exe hillshadetest`** (real elevation PNG
`testbr4files/13-4540-2813.png` + a real rendered vector tile, run offscreen - just a
`Device` + a render-target `Texture2D` + a staging-texture readback, no window needed -
through the real compiled shader, saved as PNG, twice: default sun direction and flipped
180°). **Verified numerically, not by eye** (per this project's established standard): a
PowerShell pixel diff between the two runs showed 64,737 of 65,536 pixels changed (mean
channel delta 145/765) - real, substantial, direction-dependent shading, not a static or
broken pattern. Two real bugs the compiler/runtime caught along the way, both informative
for the eventual WP8.1 port too: `SV_VertexID` rejected at the 9_3 profile (see above), and
`SharpDX.dll` 4.2.0 no longer ships `Vector2`/`Vector3` - needed the separate
`SharpDX.Mathematics` package.

**`PackageReference` doesn't work for this repo - switched to classic `packages.config` +
`HintPath` references.** Initially wired up via `PackageReference` (needed
`<RuntimeIdentifiers>win</RuntimeIdentifiers>` for restore to resolve the packages' native
assets) - built fine via `dotnet restore`/the VS-18-Insiders `MSBuild.exe` (the CLI toolchain
used throughout this project), but **VS2015 itself (used to open the real WP8.1 project
alongside these desktop test tools) hard-fails to even load a project containing
`<PackageReference>`**: `"The attribute Version in element PackageReference is unrecognized"`
- VS2015's MSBuild 14.0 toolset predates the element entirely, and this isn't a warning, it's
a load failure for the whole project. Fixed by switching both `Br4Decoder.csproj` and
`MapRender.TestApp.csproj` to the classic pattern `HikeMapy\packages.config` already uses for
`WriteableBitmapEx`: a per-project `packages.config` plus `<Reference Include="SharpDX,
Version=4.2.0.0, ..."><HintPath>..\packages\SharpDX.4.2.0\lib\net45\SharpDX.dll</HintPath>
</Reference>` for each of the 5 SharpDX assemblies, with the actual DLLs copied once into the
repo's own root-level `packages\` folder (net45 target - the newest TFM the 4.2.0 packages
ship, works fine referenced from a net48 project) rather than left in the machine-global
NuGet cache, so the repo builds standalone without any restore step at all - `RuntimeIdentifiers`
is gone too, it was only ever needed for `PackageReference`'s native-asset restore.

**Slope-color overlay — implemented, placeholder palette.** `HillshadeShaderSource.Hlsl`'s
`PSMain` now also computes `LookupSlopeColor` (the confirmed §11.4a `normalToHillslopeColor`
8-band lookup: ascending `(key, RGBA)` pairs on the `v = dot(normal,up)*1000` flatness-score
scale, last-satisfied-key wins) from its own independently-`SlopeZFactor`-scaled normal, then
composites it over hillshade via the confirmed premultiplied "over" formula
(`outAlpha = slopeColor.a + (1-slopeColor.a)*hillAlpha`) before blending onto the vector
tile. `HillshadeConstants` carries `SlopeZFactor`/`SlopeEnabled` (default off, matching real
`has_N` presets below `has_8`) plus the 8 keys/colors as `SlopeKeys0/1`/`SlopeColorN` fields.
**The palette values themselves are a placeholder** (a green→red steepness ramp keyed to
real slope angles via `v=1000·cos(angle)`) — the real `mat_slopeKeys`/`mat_slopeColors`
uniform values were never located in the wasm (§11.4a already flagged this; they're
populated from somewhere outside the traced binary). Swap
`HillshadeConstants.ApplyDefaultSlopePalette` if the real values are ever recovered; the
*mechanism* around it doesn't need to change. Verified via `Br4Decoder.exe hillshadetest`'s
third output (`hillshadetest_slope.png`, `SlopeEnabled=1`) - numerically diffed against
plain hillshade: 65,530/65,536 pixels differ, mean channel delta 214.6/765, confirming the
overlay actually fires and composites rather than being a no-op.

**Hook into `TileRenderer` — none needed**, as originally noted: `TileRenderer.Render(...)`'s
existing output (vector + raster-background composite) already *is* what the shader wants
as its vector-tile input, unmodified. With no D3D device available (or init failed - handle
gracefully, don't assume it away), the tile simply displays without hillshade via the
existing plain Phase 3c path - graceful degradation of one optional layer, not a fallback
implementation to build and maintain.

**Shader compilation - runtime, for now; precompiled `.cso` before this ships.** The
verification harness compiles `Hillshade.hlsl` from source at runtime via
`SharpDX.D3DCompiler` - simplest path for bring-up, explicitly called out as a
simplification. Before a real WP8.1 build, this should move to offline `fxc.exe /T
ps_4_0_level_9_3` (and `vs_4_0_level_9_3`) precompiled bytecode embedded as a build
`Resource` on both platforms - same reasoning as the explicit feature-level-9_3 device
request: the desktop viewer should compile and run *exactly* what the phone will, not a
runtime-compiled stand-in for it.

### Phase 4b continued — wired into `MapRender.TestApp` (DONE) + rotation (DONE)

**`HillshadeRenderer` is now live in the actual viewer**, not just the standalone
`hillshadetest` harness. `MainWindow` creates one `Device`/`HillshadeRenderer` at startup
(same hardware-then-WARP fallback pattern), and `LoadTile`'s background-`Task.Run` continuation
(which already runs on the UI thread via `Dispatcher.BeginInvoke`, for the existing
CPU-render-then-display handoff) calls a new `ApplyHillshadeIfEnabled` step there before
caching/displaying a tile's pixels. Deliberately done on the UI thread, not the background
worker thread: SharpDX's immediate `DeviceContext` isn't safe to drive from multiple threads,
and several `LoadTile` calls can be in flight concurrently while panning - the UI-thread
Dispatcher already serializes per-tile completion one at a time, so this is the natural,
already-existing serialization point, not a new one built for this.

**Real per-zoom constants, not placeholders**, resolved via the style plumbing added this
pass:
- `RasterLayerSource` gained `TileZoom`/`RasterProcessor`/`Overlap` (parsed from
  hillshadeAndSlopeLayer's real `<source zoom dataZoom tileZoom type path overlap
  rasterProcessor>` attributes - previously only `DataZoom`/`Type`/`Path` were read, since the
  raster-background pass skipped every `type="online"` source including this one).
- `MapStyle.HillshadeProcessors` (new `Dictionary<string, HillshadeProcessorConfig>`) parses
  the previously-fully-skipped `<rasterDataProcessors><hillshadeAndSlope name="has_N" .../>`
  block - real `shade-zFactor`/`center-opacity`/`max-opacity`/`slope-zFactor`/precision per
  preset, plus `slope-enabled` (a literal `"false"` below `has_8`, a style-config token
  `"[hillslope]"` at `has_8` and above - exposed as `SlopeConfigured: bool` since this project
  has no style-config engine to evaluate `[hillslope]` itself, that's the viewer's own Slope
  toggle's job). Verified against the real file via a new `Br4Decoder.exe style` printout:
  all 12 `has_N` presets and all 13 `hillshadeAndSlopeLayer` per-zoom sources match the raw
  XML exactly (`has_12`..`has_16` genuinely have no `slope-zFactor` attribute in the real
  file, confirmed by inspection - falling back to 1.0 there is correct, not a parsing gap).
- `CellSizeMeters` now comes from the real Web Mercator ground-resolution formula
  (`156543.03392·cos(lat)/2^tileZoom`) evaluated at the elevation tile's own row/tileZoom,
  scaled by `256/(elevWidth - 2·overlap)` to account for the elevation texture's actual pixel
  resolution vs. the nominal 256px tile it covers - an approximation (real per-pixel
  resolution varies slightly across the tile's spanned latitude, and the 256-vs-512 "2x
  retina" scale factor is inferred from real tile dimensions rather than an explicit style
  attribute), but a real geography-derived value, not the prior flat placeholder of 20.

**Elevation tile lookup**: new `FileTileStore.GetElevationTileBytes(tileZoom,x,y)` (same
file-search pattern as every other lookup, preferring a `/terrain-v1/` path match) - the
corpus has 213 real `terrain-v1` elevation PNGs on disk. Given a display tile `(z,x,y)`,
`ApplyHillshadeIfEnabled` looks up `hillshadeAndSlopeLayer`'s source for `z` (absent below
z7 - no hillshade there, matches the real style), then right-shifts `(x,y)` by
`z - source.TileZoom` to find the covering elevation tile. **Geographic alignment note**:
this correctly locates the elevation tile that actually covers the requested vector tile
(unlike the standalone `hillshadetest` harness, which deliberately used two unrelated
tiles) - confirmed by hand for the viewer's own default startup view (z17 at
lat 49.8979794/lon 18.0940104 resolves to elevation tile `15-18030-11127.png`, which exists
locally), so real hillshade is visible immediately on launch, not only after panning to a
denser corner of the corpus. No elevation tile found locally (the common case away from the
corpus's scattered terrain coverage) → falls back to the plain CPU tile unchanged, same
graceful-degradation contract as everywhere else in this project.

**Real bug caught by actually looking at the viewer, not by inspection: elevation texture
crop was missing entirely.** Locating the *correct* covering elevation tile (above) is only
half the problem - one elevation tile's core (excluding its `Overlap` border) covers a
`2^shift x 2^shift` grid of display tiles wherever `shift = z - source.TileZoom > 0` (true
for every real zoom above the elevation source's own tileZoom - e.g. z16-19 all share one
tileZoom=15 elevation tile per quadrant). The shader's `PSMain` sampled the elevation texture
at the SAME full `[0,1]` UV range for every one of those display tiles regardless of which
quadrant it actually was - so all `n^2` neighboring tiles rendered the exact same
(inappropriately squished-to-fit) terrain slice, producing visibly repeating hillshade
patterns and hard seams at each block boundary, with shading that consequently didn't match
the real terrain at that location at all. Confirmed both from a user screenshot at z15 and
by inspection of the shader - `i.uv` was used unmodified for every `DecodeElevation` call,
with no per-tile sub-rect applied anywhere. Fixed by adding `ElevUvOffset`/`ElevUvScale` to
`HillshadeConstants`/the shader's constant buffer: `MainWindow.ApplyHillshadeIfEnabled` now
computes this display tile's `(subX,subY)` position within its covering elevation tile's
`n x n` grid and derives the UV sub-rect of the elevation texture's core (excluding
`Overlap`) that corresponds to just this tile; `PSMain` samples
`ElevUvOffset + i.uv * ElevUvScale` instead of raw `i.uv` for every elevation lookup (the
Sobel step size stays in raw-texel units - unaffected by which sub-rect is being read, since
it's still the same physical elevation texture). `VectorTex` sampling is untouched (always
1:1 with the display tile, no cropping needed there). **Verified numerically** via a new
`Br4Decoder.exe hillshadecroptest` command: renders two real horizontally-adjacent z16
sub-tiles sharing one real `15-18030-11127.png` elevation source (`shift=1`, confirmed real
`overlap=2` from the style) - 61,438/65,536 pixels (93.7%) differ between them, confirming
each now shows a genuinely different geographic slice rather than the old repeated/squished
pattern.

**Second real bug, found from the same round of actual use: visible blocky "stepping" in the
shading at close zooms.** Root cause: `ElevationTex`'s sampler was point (nearest-neighbor)
filtered. Once the crop fix above makes a display tile sample only a small sub-rect of its
covering elevation texture (the normal case at any zoom above the elevation source's own
`tileZoom`, worse the higher above it), each raw elevation texel spans many display pixels -
point sampling turned every elevation texel's boundary into a hard visible block edge in the
final shading. **Fixed with a manually-interpolated bilinear elevation sample
(`DecodeElevationBilinear`), not hardware bilinear filtering** - decode all 4 neighboring
texels to real elevation floats first, then `lerp` those, rather than letting the GPU
interpolate the raw encoded texture directly. Hardware-filtering `ElevationTex` directly
would have been a **second, different** bug: R/G/B each encode a different byte of one
packed 24-bit integer (`DecodeElevation`'s formula), so independently averaging the channels
is only coincidentally close to correct and produces real glitches at any texel pair that
crosses a byte-carry boundary (e.g. B rolling 255→0 while G increments) - decode-then-lerp
sidesteps this by construction. All 8 Sobel taps in `PSMain` now go through
`DecodeElevationBilinear` instead of the point-sampled `DecodeElevation` (which the bilinear
helper still calls internally, 4x per sample). Re-verified both `hillshadetest` (still
64,737→65,421/65,536 pixels differ on the 180° sun flip, mean channel delta 145.3/765 -
unchanged shading behavior) and `hillshadecroptest` (still 93.7% differ between adjacent
sub-tiles) after this change - the smoothing fix didn't alter the underlying shading math,
only how the elevation input is sampled.

**Third fix, not a bug but a real-use tuning gap: hillshade opacity was too strong.**
Applying the style's real, confirmed `center-opacity`/`max-opacity` values exactly as
extracted from the wasm rendered visibly stronger in this shader than on the real map - most
likely because the real 2-stage pipeline's CPU-baked normal map (`HillshadeShaderSource`'s
own doc comment already flagged this asymmetry) picks up some smoothing/AA this project's
direct one-shot elevation→normal path doesn't reproduce, not a misread constant. Rather than
guess at a single "correct" replacement value, added a live `OpacitySlider` (10-100%,
default 40%) that scales `CenterOpacity`/`MaxOpacity` before they reach the shader -
`MainWindow._hillshadeOpacityScale`. Dragging it reuses `ReshadeActiveTiles` (the same
mechanism built for rotation reshading) rather than a full cache-clearing reload, since a
slider fires continuously while dragging.

**Fourth fix: stepping was still visible after bilinear decoding, from a genuinely coarse
DEM, not a sampling bug this time.** Bilinear-decoded taps only interpolate BETWEEN
neighboring elevation texels - they can't add detail the source DEM itself doesn't have, and
this corpus's real elevation data is coarse enough that its own quantization/resolution
terracing was still visible, especially (per direct user report, with a real screenshot) on
gently-sloped/flat ground where the human eye is most sensitive to banding. Two independent
mitigations, both added as live sliders (same `ReshadeActiveTiles`-reuse pattern as
`OpacitySlider`) rather than fixed shader constants, since there's no principled "correct"
value for either - low-res-DEM-hiding is inherently a taste/dial-in problem:
- **`SmoothTexels`** (fixed at 1.5, not yet exposed as its own slider) widens the Sobel
  gradient's sampling step beyond the raw 1-texel spacing, low-pass-filtering the normal
  field itself. The physical "run" distance (`CellSizeMeters`, now scaled by the same
  `SmoothTexels` factor in `PSMain`) scales together with the step, so this changes how
  *local* the gradient is without changing the overall rise-over-run shading calibration.
- **`FlatDampSlider`** (0-100%, default 70%, `MainWindow._flatDampStrength` →
  `HillshadeConstants.FlatDampStrength`) fades hillshade alpha toward transparent in
  low-signal areas. **First version was a real, confirmed no-op** - see the next entry.

**Verified numerically after both changes**: `hillshadetest`'s sun-flip diff is still
65,417/65,536 pixels (mean channel delta 145.18/765, was 145.3 before - direction-sensitivity
preserved) and `hillshadecroptest`'s adjacent-sub-tile diff is still 93.4% (was 93.7% - crop
fix preserved) - confirms the smoothing/damping changes affect visual quality only, not the
underlying shading correctness the earlier fixes established.

**Fifth fix: `FlatDampSlider` was a genuine no-op at first, root-caused by actually measuring
data rather than re-guessing.** User report: dragging the slider from 0% to 100% produced
*zero* pixel difference and no re-render flicker. Root cause was NOT a wiring bug (constant
buffer layout, `ReshadeActiveTiles` invocation, `WritePixels` in-place update were all
already correct and already proven working by `OpacitySlider`) - it was the flatness metric
itself: the first version gated on `smoothstep(0.995, 0.9995, hillNormal.z)`, i.e. the
*final, zFactor/CellSizeMeters-scaled* normal's z-component. **Isolated with a new
`Br4Decoder.exe flattest` command** (renders the same real tile with `FlatDampStrength=0` vs
`=1`, diffs them) run against the standalone `hillshadetest` harness's alpine elevation tile:
only 3/65,536 pixels differed - confirming the threshold window essentially never triggered
on real mountainous terrain, independent of any live-viewer wiring at all. **Root cause
found by actually measuring**, not more guessing: a new `Br4Decoder.exe gradstats` command
computes the real (raw, un-zFactor-scaled) Sobel gradient-magnitude distribution across an
elevation tile on the CPU, replicating the shader math exactly. Real numbers: the alpine test
tile's gradient magnitude has median ~42m (min 0.8, max 323) - nowhere close to the
`hillNormal.z`-based threshold's implied near-zero-gradient window - while the user's actual
gently-rolling screenshot area (`15-18030-11127.png`) has median ~1.7m (p10 0.3, p90 4.9) -
**a ~20x difference between two real areas**, which is also why a single fixed threshold
could never have worked at all, for either area, at any value.

**Fixed twice over**: (1) switched the metric itself from the final scaled normal's
z-component to the RAW (un-zFactor-scaled) Sobel gradient magnitude in real meters
(`length(float2(dx,dy))` computed before either zFactor is applied) - independent of the
separately-uncertain `CellSizeMeters`/`ShadeZFactor` shading calibration, so it stays
meaningful regardless of how those are tuned; new `HillshadeConstants.NoiseFloorRange`
(x=low, y=high meters) replaces the old fixed smoothstep bounds. (2) Made it a live
`NoiseFloorSlider` (0-20m, default 1.0 - `MainWindow._noiseFloorLow`, high = low×6 fixed
ratio) rather than any fixed constant at all, precisely because the ~20x real-world variance
above means no single value generalizes across areas - same reasoning as `OpacitySlider`,
just with harder numeric proof this time that a fixed value was actually broken, not merely
suboptimal. **Verified numerically with real thresholds from `gradstats`**: against the
user's actual rolling-terrain tile with `NoiseFloorRange=(1.0, 6.0)` (informed by its real
p10=0.3/median=1.7/p90=4.9), `FlatDampStrength=0` vs `=1` now differ on 18,855/65,536 pixels
(28.8%) - a real, substantial, working effect, not the old no-op.

**UI**: "Hillshade"/"Slope color" checkboxes in the status bar. Toggling either clears
`_renderCache` and every active tile before re-rendering - necessary because shading is baked
directly into the cached pixels (no separate translucent layer, consistent with how this was
always documented to work), so a stale cache entry from before the toggle would otherwise
keep showing the old shading state, and would also poison `BuildFallback`'s
ancestor/descendant synthesis with wrongly-shaded material.

**Rotation**: `MapCanvas` (not `PinCanvas`, matching the existing layer-structure comment)
gets a `RotateTransform` with `RenderTransformOrigin="0.5,0.5"`, driven by two ±15° buttons
and a reset button.

**Light-mode toggle - now actually implemented ("Screen-relative light" checkbox), not just
designed.** Fixed (default, unchecked) rotates the already-shaded tile grid as one plain
image, no reshade - correct as-is, since mapy.cz's hillshade has no perspective/camera
component. ScreenRelative reshades so the sun always appears to come from the same place ON
SCREEN regardless of heading:
- `GetEffectiveSunDirection()` returns the plain confirmed default sun vector in Fixed mode;
  in ScreenRelative mode it rotates that vector's XY by `RotateScreenToMap` (a small shared
  helper - see below) using the current `_rotationDegrees`, so that after `MapRotateTransform`
  visually rotates the canvas by that same angle, the baked-in shading appears at a constant
  screen orientation.
- `SetRotation` calls `ReshadeActiveTiles()` whenever ScreenRelative is on - re-runs GPU
  shading for every tile currently in `_activeTiles`, using kept-around raw (pre-shade) vector
  pixels (`_activeRawVectorPixels`, populated alongside every real `LoadTile` completion,
  evicted in lockstep with `_activeTiles`) so no vector geometry is ever re-rendered, only the
  GPU shading pass re-runs. Updates each tile's already-existing `WriteableBitmap` in place
  via `WritePixels` (no `Image`/`Canvas.Children` churn) and refreshes `_renderCache` so it
  stays consistent with what's actually on screen.
- **No ~5fps throttle timer was built** - rotation in this UI is only ever discrete ±15°
  button clicks (no continuous drag-to-rotate gesture exists), which already self-throttles
  far below anything a timer would need to guard against. A future drag-to-rotate gesture
  would need to add real throttling before reusing `ReshadeActiveTiles` on every mouse-move.

**Mouse-drag panning now accounts for rotation - a real bug, found and fixed.** The drag
handler computed a map-space pan directly from the raw screen-space mouse delta, which is
only correct when the canvas isn't rotated - once `MapRotateTransform` rotates `MapCanvas`,
a screen-space drag delta no longer equals a map-space pan (confirmed backwards at 180°,
reported directly from actual use). Fixed with the same `RotateScreenToMap(dx, dy,
mapDegrees)` helper used for the sun-direction rotation above (`(dx cos φ - dy sin φ, dx sin
φ + dy cos φ)` with `φ = -mapDegrees` - the exact inverse of `RotateTransform`'s own
clockwise-in screen-space convention) - `Viewport_MouseMove` now converts the raw drag delta
into `MapCanvas`'s local (unrotated) space before applying it to `_centerX`/`_centerY`.

**Multi-tile texture residency - still resolved by construction, including for reshade-on-
rotate.** The earlier-flagged gap (`HillshadeRenderer` only tracking one tile's textures at a
time) still doesn't need solving even with `ReshadeActiveTiles` reshading many tiles per
rotation: each tile's `LoadTile`+`Render`+readback still runs to completion (sequentially, on
the UI thread) before the next tile's starts - `ReshadeActiveTiles` loops over
`_activeRawVectorPixels` one tile at a time, reusing the single `HillshadeRenderer` instance
each iteration, the same pattern `ApplyHillshadeIfEnabled` already used for ordinary tile
loads. True simultaneous multi-tile GPU residency would only become necessary for a
continuous (non-discrete) relighting gesture needing sub-frame latency across many tiles at
once - not needed here, since discrete rotation steps have no such latency budget.

## Phase 5 — Platform hosting and the map control (trimmed — WP8.1 only)

> **App architecture lives in `PHONE-APP-PLAN.md`** (module contracts, layer bands, tap
> dispatch, folder structure, staging). This section stays the *renderer-side* checklist of
> what the phone host must supply; that file says how the app around it is assembled so
> navigation/search/place-detail can be added later without a second 3000-line map page.
> The host project is `MapyCzWpClient` (blank, in the solution) — **not** `HikeMapy`, which
> stays the older GPX app.

**Trimmed:** the WPF pieces originally planned here (`WpfImageDecoder`, a file-backed
`ITileStore`, the render-and-display loop) moved to Phase 3c above, built as a real
interactive viewer rather than deferred — `MapRender.TestApp` is now their home and the
proven reference implementation this phase ports from. What's left here is WP8.1-specific:

- `SilverlightImageDecoder` (`BitmapImage.SetSource` → `new WriteableBitmap(bmp).Pixels`).
- `IsolatedStorageFile` + `Windows.Web.Http`-backed `ITileStore` for the phone (real network
  fetch + cache), mirroring the existing `MapCache` pattern in
  `HikeMapy/TileMapControl.xaml.cs:358-410`.
- Buffer → bitmap: Silverlight `Array.Copy` into `wb.Pixels` then `wb.Invalidate()` (WPF's
  `WriteableBitmap.WritePixels` equivalent already proven in Phase 3c).
- In `TileMapControl`, replace `LoadTile`'s raster fetch with a render call; keep the
  existing grid placement, cache and eviction logic in `UpdateTiles`
  (`TileMapControl.xaml.cs:265-356`) unchanged — port Phase 3c's viewport/pan/zoom logic here
  (touch/manipulation events instead of mouse, otherwise expected to be a close port). Render
  off the UI thread, marshal back via `Dispatcher.BeginInvoke` as `SetTrackData` already does.

**Rotation — tile the grid first, then rotate the whole grid.** Rotating tiles individually
is wrong: rotated squares do not tile and leave diamond gaps. Apply a single
`RotateTransform` (composed with the existing `ScaleTransform`) to `MapCanvas` about the
viewport centre, and widen the tile loop to cover the axis-aligned bounding box of the
*rotated* viewport rectangle in map space (up to √2× the tile count at 45°). Overlays that
must stay upright — text, POI icons, UI — go in a sibling canvas that is **not** rotated,
with each item positioned by transforming its map point through the same rotation. That
sibling canvas ends up holding two label layers stacked in a fixed order (bottom → top):
a single rasterized-curved-labels `Image` (Phase 6's line-following engine output, already
upright since it's composited in screen space) below the native XAML label elements (Phase
6's point-label engine). Because the shared `CollisionIndex` (Phase 6) already prevents the
two engines' labels from occupying the same screen pixels, this fixed z-order is enough —
there is no case where a curved road name needs to sit *above* a city name it doesn't
overlap.

---

## Phase 6 — Text and shields

**Pre-implementation correction (checked against the actual code, not assumed):** step 1 of
the Pipeline below says "`TileRenderer` already emits an `OverlayItems` list per tile" - that
is **not true yet**. `TileRenderer.DrawFeatures` currently hits `SkippedSymbolizer` (text/
shield) and does a documented no-op (`TileRenderer.cs` around line 213: "intentionally no-op
here rather than throwing"). No `LabelCandidate`/`OverlayItems` collection exists anywhere in
`MapRender.Shared` yet - this whole section was written as a forward design, phrased in a
couple of places as if already built. Building that collection (walking the same
per-feature/per-symbolizer dispatch `DrawFeatures` already does, but for `SkippedSymbolizer`
entries with a resolved label string instead of skipping) is genuinely the first real piece
of work, not a given input to build on top of.

**Two questions answered explicitly** (asked directly, and worth pulling out of the Pipeline
prose below where they were previously only implied):

- **What does collision detection render against?** Other **labels only** - never the
  underlying vector/raster map content. Text always draws on top of everything else
  unconditionally; the problem collision solves is two labels (a road name and a city name,
  or two road names) landing on overlapping screen positions and becoming illegible together.
  It's also the entire mechanism behind zoom-dependent label density (a coarse zoom only has
  screen room for a few city names; more labels "fit" and appear as you zoom in) - that's
  collision rejection working as intended, not a separate feature. This is also *why* label
  placement is architecturally a **whole-viewport** pass, not a per-tile one, unlike every
  other layer so far: two tiles rendered independently can't know about each other's labels,
  so a road name spanning a tile boundary or two labels in neighboring tiles that happen to
  land close together can only be resolved by reasoning over the whole visible set at once -
  Phase 3/4/4b's per-tile cache/composite model doesn't extend to text, by design.
- **How does a path-following label (road/river/ridge name) stay upright across rotation?**
  **Not** two pre-rendered 0°/180° copies - that would double storage for no benefit, since
  text is never tile-cached in the first place (it's redrawn fresh in screen space on every
  layout pass anyway, so there's nothing to "pre-render" ahead of time to save). Instead,
  `LinePlacer` computes the label's screen-space tangent angle **under the current rotation**
  each time it lays a candidate out, and picks which end of the polyline to start reading
  from based on that angle: if the tangent's screen-space direction falls in the "upside-down"
  half (further than 90° from screen-right, i.e. its horizontal component points left), walk
  the polyline from the other end instead, so glyphs always end up right-side up. This is a
  strict generalization of the "two versions, 0° and 180°" idea - it handles *any* rotation
  angle correctly (not just exactly 180°) via the same one check, and it's the standard
  cartographic technique for this (real map renderers, including mapy.cz's own real behavior,
  do exactly this - flip reading direction, never render upside-down text). Already named in
  the Pipeline's Place step below ("flip the run if it would read right-to-left on screen")
  but stated here explicitly since it's easy to miss as one clause among many. The **upright**
  engine (city/point labels) has no equivalent concern at all - it's never drawn along a path,
  so it's simply always horizontal in screen space regardless of heading, by construction.
  Rotation already invalidates the curved-label pass same as a pan does (see Performance
  below), so recomputing the flip on every rotation change is free - it's not extra work on
  top of what already has to happen.

Text is **not baked into tiles**. It is placed and drawn in *screen* space, after the tile
grid is rotated, so labels stay upright. That is not just a visual preference — it is
architecturally required: identical labels must be deduplicated and collision-tested across
the whole viewport, which is impossible inside an isolated 256×256 tile.

### What the style actually asks for

2450 `<textsymbolizer>` + 245 `<shieldsymbolizer>`. Attribute vocabulary, with the values
that actually occur:

- **Font**: `face-name` (direct) or `fontset-name` (first face wins, the rest are
  CJK/Arabic/Armenian fallbacks irrelevant to Czech). 8 distinct faces are used:
  Liberation Sans Narrow Bold (~2100 of 2695 references — implement this one first),
  Inter Regular/Bold/Italic/Bold Italic, Tinos Bold/Bold Italic/Italic.
  `wasm/styles/17/{v}/fonts/` already holds 6 of them; **Inter Bold** and **Tinos Italic**
  still need fetching (URL-encoded spaces, e.g. `Inter%20Bold.ttf`).
- **Fill**: `fill`, `size` (10–20, mostly 11–13), `character-spacing` (rare).
- **Halo**: `halo-fill` (`#ffffff`), `halo-radius` (1 / 1.5 / 2 / 2.5 / 3), `halo-opacity`.
- **Anchor**: `dx`/`dy`, `vertical-alignment` (middle / bottom / top / auto),
  `horizontal-alignment` (middle / left / right / auto / adjust).
- **Wrapping**: `wrap-width` (50–90 px), `justify-alignment` (center / left / right),
  `wrap-character-attribute="wrapchar"` — the break character comes from a feature attribute.
- **Placement along lines**: `max-char-angle-delta` (30° on 1856 of them, i.e. reject a
  placement whose per-character turn exceeds it), `spacing` (repeat interval along the line,
  150–700), `repeat-distance` (min gap between two instances of the *same string*, 50–500),
  `margin` (collision-box padding), `label-position-tolerance` (how far a label may slide).
- **Rich text**: 132 symbolizers nest a run, e.g. `[name] <format size="11">[name_en]</format>`.
- **Rotation from data**: 4 use `orientation="angle"` + `forceOrientation`, reading the
  GeometryAngle360 attribute (value type 13, already decoded).
- Some attribute *values* are themselves expressions — `dy="dy"` means "take dy from the
  feature attribute named `dy`". Parse rule: non-numeric value ⇒ attribute reference.

Shields are a text label centred on a sprite frame (`imgSrc` + `width`/`height` +
`transform="scale(0.52)"`) — road numbers, `E 40` / `E 55` style. Same placement machinery,
one extra sprite blit underneath.

### Two engines, split by geometry kind

Labels split cleanly along a line you already identified in the source-material
investigation: **city/field/POI-style labels are always upright** (Point geometry), while
**road/river/region/contour-elevation labels curve along their feature** (Line/Polygon
geometry). That is exactly the natural split between a native UI text control and a custom
rasterizer, so two engines share one pipeline:

- **Upright engine (XAML)** — every `LabelCandidate` whose feature geometry is `PointGeometry`:
  city/village/settlement names, field names, house numbers (`addr`), POI-style text
  (`text2`), and **shields** (always point-anchored). Rendered with native
  `TextBlock`/`Glyphs`, using the actual 8 style fonts **bundled as build-time `Content`**
  in both `HikeMapy` and `MapRender.TestApp` (`Build Action = Content`, referenced as
  `/AssemblyName;component/Fonts/Inter%20Bold.ttf#Inter Bold` — confirmed as the standard
  WP8.1 Silverlight mechanism for custom fonts). Handles wrapping, alignment, and halo
  through whatever the platform gives it — see the per-platform note below.
- **Curved engine (rasterizer)** — every `LabelCandidate` whose feature geometry is
  `MultiLineGeometry`/`PolygonGeometry`: street names, watercourse names, region/mountain
  names, `text_vysky-vrstevnic` contour-elevation numbers. Backed by `StbTrueTypeSharp` for
  glyph metrics and bitmaps, composited through the same `PixelBuffer` machinery already
  built in Phase 2, because there is no platform API anywhere that draws per-glyph text along
  an arbitrary path.

Both engines consume the same `LabelCandidate` list and share one `CollisionIndex`, so a
city name and a road name never overlap regardless of which engine draws them. Rotation
itself already exists and is live, not hypothetical - `MapRender.TestApp`'s
`MapRotateTransform` on `MapCanvas` (Phase 4b) - and `PinCanvas`, the always-upright sibling
layer both label engines will draw into, was already reserved for exactly this purpose since
Phase 3c (see that section's own layer-structure doc comment). So "how the two draw layers
stack" is settled, not still to be designed: `MapCanvas` (rotated raster tiles) below,
`PinCanvas` (unrotated - both label engines, and Phase 7's POI pins later) above.

### What the style actually asks for, and which engine handles it

- **Font**: `face-name` (direct) or `fontset-name` (first face wins, the rest are
  CJK/Arabic/Armenian fallbacks out of scope per the script-coverage decision below). 8
  distinct faces are used: Liberation Sans Narrow Bold (~2100 of 2695 references — implement
  first), Inter Regular/Bold/Italic/Bold Italic, Tinos Bold/Bold Italic/Italic.
  `wasm/styles/17/{v}/fonts/` already holds 6; **Inter Bold** and **Tinos Italic** still need
  fetching (URL-encoded spaces, e.g. `Inter%20Bold.ttf`). Both engines use the same 8 files —
  the upright engine as bundled `Content`, the curved engine loaded through `ITileStore`.
- **Fill / size / character-spacing** — both engines.
- **Halo** (`halo-fill`, `halo-radius`, `halo-opacity`) — the curved engine gets this for
  free (alpha-dilate the cached glyph bitmap by `halo-radius`, fill, then draw the glyph on
  top). The upright engine has no such API on either platform in the same shape, so it fakes
  it identically on both: render the same text 8 times at compass offsets scaled by
  `halo-radius` in `halo-fill`, then once more in `fill` on top. Deliberately **not** using
  WPF's nicer `GlyphRun`→`Geometry`→`Pen` outline (better quality but Silverlight-only-worse),
  so upright labels look the same on both platforms rather than the platform with more APIs
  quietly winning.
- **Anchor / alignment** (`dx`/`dy`, `vertical-alignment`, `horizontal-alignment`) — upright
  engine only; maps directly to `TextBlock`/`Canvas` positioning.
- **Wrapping** (`wrap-width`, `justify-alignment`, `wrap-character-attribute`) — upright
  engine only, and it's native `TextBlock.TextWrapping` + `TextAlignment` — this is the main
  thing the hybrid split removes work from: no custom line-breaking/justification code needed.
- **Placement along lines** (`max-char-angle-delta`, `spacing`, `repeat-distance`, `margin`,
  `label-position-tolerance`) — curved engine only.
- **Rich text runs** (132 symbolizers nest e.g. `[name] <format size="11">[name_en]</format>`)
  — upright engine, as a multi-run `TextBlock`/`Inline` (`Run`s with per-run `FontSize`).
- **Rotation from data** (`orientation="angle"` + `forceOrientation`, GeometryAngle360
  attribute, value type 13, already decoded) — whichever engine owns that feature; on the
  upright side this is a single `RotateTransform`, not per-glyph.
- Some attribute *values* are themselves expressions — `dy="dy"` means "take `dy` from the
  feature's own attribute named `dy`". Parse rule: non-numeric value ⇒ attribute reference.
  Applies to both engines.

### Structure (added to `MapRender.Shared`, plus one platform-specific piece)

```
Text/
  GlyphMetrics.cs      StbTrueTypeSharp-backed advance/bearing lookups - shared source of
                       truth for collision-box ESTIMATES on both engines (see Pipeline step 4)
  GlyphCache.cs        (face,size,codepoint) -> alpha bitmap, via StbTrueTypeSharp glyph
                       bitmap rendering (no separate outline-to-path step needed), LRU bounded
  FontStore.cs         face-name / fontset-name -> loaded StbTrueTypeSharp font, via ITileStore
Label/
  LabelCandidate.cs    symbolizer + resolved string + geometry kind + anchor point or
                       polyline, all in tile-local metres so it survives any rotation
  LabelEngine.cs       viewport pass: project -> classify (point vs line/polygon) ->
                       dedupe -> lay out -> place -> collide -> dispatch to the right engine
  LinePlacer.cs        curved engine only: walks a polyline by arc length; per-glyph
                       position/angle; rejects on max-char-angle-delta; repeats every `spacing`
  CollisionIndex.cs    shared by both engines: uniformly-bucketed grid of rotated rects,
                       margin-padded
  CurvedLabelRenderer.cs   halo pass then fill pass into one viewport-sized overlay
                       PixelBuffer, for every line/polygon-geometry candidate that survived
                       collision
Platform/
  IUprightLabelHost.cs     Add/Update/Remove(LabelCandidate placement) -> pooled native
                           text element; implemented per-platform (below)
```

`WpfUprightLabelHost` / `SilverlightUprightLabelHost` (in `MapRender.TestApp` / `HikeMapy`
respectively, not the shared project — they're genuinely platform-specific XAML code) pool
`TextBlock`/`Border`/`Image` elements in the upright sibling canvas from the Phase 5 rotation
note, keyed by a stable label id so panning reuses elements instead of recreating them.

### Pipeline

1. **Collect** — `TileRenderer` already emits an `OverlayItems` list per tile (Phase 3, step
   6). Each entry is a `LabelCandidate`: the symbolizer, the string resolved by FNV-1 lookup
   of the `[expr]` names against the feature's attributes, the underlying geometry kind, and
   the geometry itself kept in **tile-local metres**. Cached with the decoded tile; no
   re-decode on pan or rotate.
2. **Project** — for the current viewport, transform each candidate's anchor/polyline to
   screen pixels through the same rotation the tile grid uses.
3. **Classify** — `PointGeometry` → upright engine; `MultiLineGeometry`/`PolygonGeometry` →
   curved engine. (Shields are always `PointGeometry` by construction, so this rule alone
   routes them correctly — no separate shield-specific branch needed.)
4. **Lay out / estimate** — both engines get an approximate bounding box from
   `GlyphMetrics` before anything is actually drawn: the curved engine needs this to walk
   `LinePlacer`, and the upright engine needs it to run collision *before* creating a real
   `TextBlock` (native `Measure()` off-tree has async font-loading timing risk on
   Silverlight specifically, so it's not used for this). The `margin` padding absorbs the
   small delta between this estimate and the upright engine's actual final layout.
5. **Order & dedupe** — process candidates in mapping draw order; first placement wins.
   Deduplicate identical strings closer than `repeat-distance`.
6. **Place** —
   - *upright*: anchor + `dx`/`dy` + alignments; if it collides, try offsets within
     `label-position-tolerance` before giving up.
   - *curved*: walk the polyline by arc length; at each candidate start, step glyph by glyph
     placing each at its arc position with the tangent angle; abort that start if any
     inter-character angle delta exceeds `max-char-angle-delta`; flip the run if it would
     read right-to-left on screen; then advance by `spacing` and try again.
7. **Collide** — every placed label's `margin`-padded bounding box goes into the one shared
   `CollisionIndex`; anything overlapping is rejected, regardless of which engine it belongs to.
8. **Draw** — curved survivors go through `CurvedLabelRenderer` into the shared overlay
   `PixelBuffer` (halo pass via alpha-dilated cached bitmaps, then fill). Upright survivors
   go through `IUprightLabelHost` (add/update/remove real elements, positioned/rotated by
   `RotateTransform` only for `orientation="angle"` cases). Shields draw their sprite as an
   `Image` behind their `TextBlock`.

### Script/shaping scope

Both engines target **simple-shaping scripts only** — Latin, Cyrillic, Greek, CJK, Hangul:
anything that's a direct codepoint→glyph lookup with no contextual reshaping. This matches
what's actually on the map: mapy.cz always pairs a foreign place name with its Latin
transcription (confirmed in Thailand/Japan/China samples), so full Arabic/Indic shaping
support isn't needed for map legibility. `[name_en]`/`[name_simple]` runs render in Latin
regardless of the primary name's script, and a codepoint with no glyph in the loaded font
falls back to a tofu box or a skipped label rather than corrupting layout — documented
behavior, not silent breakage.

### Performance

The curved-engine pass is **debounced**, not per-frame: re-run after pan/zoom/rotate settles
(~150 ms), and during active gestures just translate the existing overlay bitmap. Rotation
changes curved-label shapes, so it invalidates the pass the same as a pan does. The upright
engine's element pool updates positions every frame cheaply (just a `Canvas.SetLeft/Top` +
optional `RotateTransform`), since it's real UI elements, not a bitmap redraw — pooling keeps
the element count bounded to what's currently visible rather than growing per pan. Bound
`GlyphCache` by entry count and drop it on low-memory on the phone.

### Staging

6a. `FontStore`/`GlyphCache` via StbTrueTypeSharp, `IUprightLabelHost` on both platforms
    (bundled fonts, no halo, no collision) — get city names on screen first, since it's the
    simpler engine and de-risks the font-bundling mechanism early.
6b. Upright halo (offset-copy technique), `<format>` runs, shields.
6c. `LinePlacer` + `CurvedLabelRenderer` (curved street/river names) with
    `max-char-angle-delta` and `spacing` — get "Opava" curving along its river.
6d. Shared `CollisionIndex` wired to both engines, `repeat-distance` dedupe,
    `label-position-tolerance`.
6e. `orientation="angle"` rotation, remaining fonts/fontset resolution.

### Phase 6d — real scope (2026-08-27), reverse-engineered from the actual wasm renderer

The original 6d staging note above ("shared `CollisionIndex`, `repeat-distance` dedupe,
`label-position-tolerance`") undersold this phase - it's three separable, individually
substantial problems, not one. This section replaces that one-liner as the authoritative
scope, written after directly reading real C++ method bodies out of
`wasm decomp files/release-sym-v1.13.11-lib-maps-mt.wat` (a **symbol-preserved** wasm
decompile already sitting in the repo - real mangled/demangled C++ names, not obfuscated,
found via `release-sym-v1.13.11-lib-maps-mt-module_summary.txt`'s function index, then the
actual instructions read straight out of the `.wat` disassembly at that function's line). This
is ground truth, not inference from visual comparison - cite the `.wat` line numbers below if
re-verifying.

**Correction to 6c above**: `spacing` (`CTextSymbolizer::GetSpacing`, func 4664) is **not**
the repeat interval between instances of a label along a line - that was always an unverified
assumption baked into this plan and into `LabelCandidate.Spacing`'s original doc comment. Real
`.wat` evidence (`CTextOnLineGeometryFactory`'s constructor, around .wat line 993456): when
`GetLabelPositionTolerance() <= 0`, it computes `max(spacing, textWidth) * 0.75` and stores
that as a fallback **label-position-tolerance** value, a different subsystem (search-radius
for where a candidate anchor is allowed to land, not yet fully traced end-to-end) - not the
repeat gap. Keep `Spacing` around (it's real, parsed, and does feed the working fallback `step`
in `DrawCurvedLabel` today) but do not treat it as ground truth for repeat spacing going
forward.

#### 6d.1 — The real repeat-anchor algorithm (DONE, implemented and verified this session)

`MapControl::Anchors::CLineAnchorStorage::GenerateRepeatAnchors(float step, float lineLength)`
(.wat ~line 832099):
```
if (lineLength < step * 0.5) return {};              // too short: no anchors at all
count = round(lineLength / step);                     // roundf, ties away from zero
if (count == 1) return { lineLength * 0.5 };           // ONE anchor, dead center
evenSpacing = lineLength / count;
return { evenSpacing * (i + 0.5) for i in 0..count-1 } // each centered in its own equal share
```
Each returned value is the **center** of that instance's text, not its start. Implemented in
`DrawCurvedLabel` (`MapRender.TestApp/MainWindow.xaml.cs`) - this part is solid and doesn't
depend on resolving 6d.2/6d.3 below; it directly fixed "a single instance on a straight road is
always centered" and "repeated instances are shifted vs. this renderer's old left-packed
placement."

#### 6d.2 — Real `repeat-distance` units (OPEN - formula found, NOT confirmed/calibrated)

The `step` argument above is **not** the raw `repeat-distance` XML pixel value used directly.
Real data (`Br4Decoder.exe labeltest`, "Pod Ostrou hůrkou"'s symbolizer): `repeat-distance="50"`.
Using `50` as a literal tile-pixel step crammed repeats together far worse than before (real
screenshot evidence: the name repeating so densely only "Pod os" fit before the next copy) -
this was tried and explicitly reverted back to the `max(textLength, Spacing)` fallback.

Root cause, traced in `CAnchorGeometryUpdater::SetAnchorRepeatCfg` (.wat ~line 836420):
```
field132 (the `step` GenerateRepeatAnchors actually receives) =
    (param4 + param2) * ZoomToMercatorsPerPixel(referenceZoom)
```
i.e. the raw pixel value is converted into a **Mercator/world-space distance**, calibrated at
a `referenceZoom`, not the zoom currently being rendered. `referenceZoom` itself comes from
`CAnchorGeometryUpdater::GetAnchorRepeatReferenceZoom(zoom)` (.wat ~line 834950):
```
referenceZoom = (zoom >= 20) ? 20 : roundUpToNearestMultipleOf4(zoom)
```
i.e. zoom is bucketed into {0,4,8,12,16,20} rounding up, capped at 20 - almost certainly so the
repeat layout stays stable while continuously zooming inside one bucket instead of re-laying-out
every frame. **What's still open**: whether mapy.cz's internal "zoom" here is the same numbering
as this project's br4-tile-addressing zoom (there's already a known offset elsewhere - recall
`dataGrid = displayZoom - 1, capped at 16` - so "zoom" conventions do NOT necessarily line up
1:1 across this codebase, and assuming they do here without checking would repeat the exact
mistake already made and reverted in 6d.1's step value). Naive substitution (z17 -> referenceZoom
20 -> `effectiveStep = rawRepeatDistance * 2^(currentZoom - referenceZoom)` = `50 * 2^-3` =
6.25px) makes the crowding WORSE, not better, which is a strong signal the zoom-numbering
assumption above is wrong somewhere, not that the formula itself is - **do not implement this
until calibrated**: render the same real line at 2-3 different zooms, compare on-screen repeat
spacing against real mapy.cz screenshots at those same zooms, and solve for the actual constant/
offset empirically rather than guessing again. Until then, keep the `max(textLength, Spacing)`
fallback currently in `DrawCurvedLabel`.

#### 6d.3 — Cross-tile line assembly (OPEN - newly identified this session, likely the dominant visible bug)

Even with 6d.1 and a correct 6d.2, **the repeat count is currently computed independently per
DISPLAY TILE**, on whatever short fragment of a road's geometry that tile happens to contain -
not once for the whole road. Real cause, confirmed against this project's own documented facts
(line 148 above): `dataGrid = displayZoom - 1, capped at 16` - **one `.br4` data file backs a
2x2 block of display tiles**, and any road longer than that still spans multiple SEPARATE data
files beyond that. `TileRenderer.Render(z, x, y)` decodes and clips geometry fresh per display
tile with no memory of neighboring tiles, so a long road gets its repeat-anchor algorithm run
once per display tile it crosses - independently of whether 6d.1/6d.2 are correct, this alone
produces roughly "one repeat per tile the road crosses," which is exactly what the last real
screenshot showed ("Pod Ostrou hůrkou" repeating in nearly every tile along the street).

The real engine avoids this via `MapControl::Common::CMultipartLine` (seen throughout the
`.wat` alongside `CLineAnchorStorage` - `GetLinePartStart`/`GetLinePartLength` calls) - it
assembles a road into one continuous logical line, spanning tile/data-file boundaries, BEFORE
generating repeat anchors, then only clips the resulting anchor positions (not the source
geometry) to whatever's currently visible. This project's BR4 reverse-engineering has **not**
documented a stable cross-tile feature ID (`BR4-FORMAT-SPEC.md` §6.9's "not yet traced" list
doesn't mention one, and no field resembling a persistent feature/way ID has been identified in
`CGeometryDecoder`'s output so far) - stitching may have to be done heuristically (same resolved
label text + same symbolizer/typeId + endpoints coincide within an epsilon at the shared
tile/data-file boundary), which needs verifying against real adjacent-tile data before trusting.

Recommended design: this only matters for LABEL placement, not for tile pixel rendering (which
can stay exactly as it is, per-display-tile, unaffected) - decode each underlying `.br4` DATA
file's line geometry once (cached, keyed by the data file, not the display tile), in a stable
coordinate space that survives stitching across neighbors (e.g. world/Mercator, or each data
file's own local pixel space with a known offset to its neighbors), assemble matching fragments
across data-file boundaries into one logical line per real-world road, run 6d.1's algorithm ONCE
on the assembled line's real length, then per-frame clip the resulting anchors (not the line) to
whatever's currently in the viewport.

#### 6d.4 — The real collision system (OPEN - large, only lightly traced so far)

Confirmed real, and substantially bigger than this plan's original "uniformly-bucketed grid of
rotated rects" sketch implies - real symbols found in the module summary:
`MapControl::Collisions::CCollisionScene`/`CCollisionInfo`/`CCollisionBox`/`CCollisionGroup`/
`CMapCollisionLayer`. Confirmed, not yet fully traced:
- `CCollisionInfo::GetMinRepeatDistance()`/`IsRepeatDistanceCollision()`/`GetRepeatTextHash()`
  exist on the collision record itself - meaning `repeat-distance` is used a SECOND time,
  independent of `GenerateRepeatAnchors`: as a suppression radius during global collision
  resolution against a label's own other instances (and possibly other same-text labels
  entirely, given `GetRepeatTextHash`) - not just to lay out anchors along one line.
- `CCollisionObject::SetStaticCollisionOrder`/`SetDynamicCollisionOrder`/
  `GetMajorCollisionOrder`/`CollisionOrderComparator` - a real priority system decides which
  label wins when two overlap. What actually SETS that priority (draw order in the `<mapping>`
  list, as this project's tile-pixel rendering already respects? a style-level explicit
  priority attribute not yet identified? road/POI class importance?) is not yet traced.
- `SetCollisionLayer`/`SetCollisionGroup`/`SetCanCollideWith` - labels are partitioned into
  layers/groups with configurable cross-group collision rules (e.g. so a building-number label
  and a road name CAN legitimately overlap if that's intentional, or so drawing order across
  categories doesn't just become "first symbolizer in the mapping list always wins everything").
- Real box sizing/margin (`CCollisionBox::UpdateMarginVectors`) not yet traced.

This is what's needed to fix the original nitpick #1 from early in this session ("mapy.cz
renders far fewer building numbers at the same zoom") and "a road name is sometimes just
missing near a crowded intersection" - both are global collision-arbitration outcomes, not
placement-formula bugs, and can't be matched by tuning `DrawCurvedLabel`/`DrawPointLabel` alone.

#### 6d.5 — Recommended implementation order

Not "all four at once" - each is independently valuable and 6d.3/6d.4 in particular are large:

1. **6d.4 first** (viewport-space `CollisionIndex`, even with approximate box sizes and a
   simple draw-order-based priority as a starting guess) - immediately fixes "too many building
   numbers" and general overlap near tile seams, doesn't depend on 6d.2/6d.3 existing yet, and
   is independently valuable regardless of how the other two turn out.
2. **6d.3 second** (cross-tile line assembly) - fixes "repeats every tile," the most visually
   obvious remaining bug, and makes 6d.2's eventual calibration testable on a SINGLE correct
   anchor set per road instead of N duplicated-per-tile ones.
3. **6d.2 last** (repeat-distance unit calibration) - only worth precisely calibrating once
   6d.3 means there's exactly one candidate set to compare per road; until then any calibration
   would be measuring the wrong thing (spacing between duplicate per-tile copies, not real
   repeat spacing).

#### 6d.6 — Additional ground truth found while writing the implementation plan below

A second, deeper `.wat`/XML tracing pass (2026-08-27) closed several items 6d.4 above listed
as "not yet traced". Recorded here as the factual basis for the staged plan that follows -
all of it read directly out of
`wasm decomp files/release-sym-v1.13.11-lib-maps-mt.wat` at the cited line numbers, or
counted directly out of the real `map_tourist.xml`/`poi_multiset.xml`.

**1. Collision priority is a packed 64-bit sort key, and the comparator is fully decoded.**
`CCollisionObject::SetStaticCollisionOrder(ECollisionOrderLayer layer, uint major, uint minor)`
(.wat 274615) packs all three into one u64 field:
```
staticOrder = ((u64)layer << 62) | ((u64)(major & 0x7FFFFFFF) << 31) | (u64)(minor & 0x7FFFFFFF)
```
confirmed by `GetMajorCollisionOrder()` (.wat 274686) reading it back as
`(staticOrder >> 31) & 0x7FFFFFFF`. `SetDynamicCollisionOrder(uint a, uint b)` (.wat 274673)
packs a second u64: `dynamicOrder = ((u64)(~a) << 32) | b` - note the bitwise NOT, so a
LARGER `a` sorts EARLIER. `CollisionOrderComparator` (.wat 333498) is then exactly:
```
if (staticOrder_a != staticOrder_b) return staticOrder_a < staticOrder_b;
if (dynamicOrder_a != dynamicOrder_b) return dynamicOrder_a < dynamicOrder_b;
return pointer_a > pointer_b;   // final deterministic tiebreak
```
i.e. **ascending sort, lowest key processed first, and first-placed wins** - which confirms
(rather than merely assumes) the "process in draw order, first placement wins" model the
Pipeline section above already sketched. `ECollisionOrderLayer` is only 2 bits wide (4
possible values) since it occupies bits 62-63. **Still not traced**: what map-style code
actually passes as `major`/`minor` for a text label - `CCollisionObjectOnLine`'s constructor
(.wat 955553 region) takes them as plain parameters and passes them straight through to
`CCollisionObject`, so the real source is further up its own call chain.

**2. Collision boxes are oriented quads (OBB), not axis-aligned rects.**
`CCollisionInfo::AddBox(std::array<TVector3<float>,4> const&, TVector3<double> const&)`
(.wat 329161) takes **four explicit corner points** plus an anchor.
`CCollisionBox::UpdateMarginVectors` (.wat 323934) computes normalized perpendiculars off
those corners (edge deltas, `1/sqrt(dx²+dy²)` normalization, cross-product sign test) -
i.e. the outward edge normals of an arbitrarily-rotated quad, which is textbook
**Separating Axis Theorem** setup, and `CCollisionBox::Intersect(box, float)` (.wat 324344)
is the SAT test itself. The `margin` is applied by pushing the box out along those unit
normals, not by inflating an AABB.

**3. Broadphase is a quadtree of AABBs.** Both `IsCollision` (.wat 336485) and
`IsRepeatDistanceCollision` (.wat 335728) query
`Utils::Spatial::TQuadTree<Utils::TBoundingBox<float>, void>` - so the real structure is
AABB-quadtree broadphase → OBB/SAT narrowphase, not the "uniformly-bucketed grid" the
original Phase 6 sketch guessed at.

**4. `MapControl::LinkedLines` IS the real cross-tile line assembly system 6d.3 was missing.**
Full namespace: `CLineCollection` (`AddLinePart`, `MergeLines`, `FindStartPoint`,
`FindEndPoint`, `RemoveLinePart`, inner `CLinkedLine`), `CLinePart` (`GetNextPart`/
`GetPrevPart`/`GetCollectionPartHash`/refcounted), `CLinePartInfo`, `CLinkedLinesRegister`
(`RegisterLinePart`/`ReleaseLinePart`), and free function `ComputeCollectionPartHash`.
`CCollisionObjectOnLine`'s constructor takes a `vector<CLinePartInfo>&&` - i.e. a line label's
collision object is built over the ASSEMBLED multi-part line, confirming assembly happens
before placement/collision, exactly as 6d.3 predicted.
**`ComputeCollectionPartHash(uint64 const& baseHash, TVector2<double> const& endpoint,
CSharedVectorData const& attrs, uint64& outA, uint64& outB)`** (.wat 945775) is
**FNV-1a 64-bit** (offset basis `0xCBF29CE484222325`, prime `0x100000001B3` - note this is
FNV-1**a**, distinct from the FNV-1 32-bit already confirmed for attribute-name hashing
elsewhere in this project) run over **the endpoint's raw 16 bytes** (the two `double`s, byte
indices 0..15, fully unrolled in the disassembly) and over **up to 8 of the feature's
attribute values** (`min(count,8)` 8-byte entries). So line-part identity is:
*exact bitwise endpoint coordinates* + *the feature's own attribute values*. Exact hashing,
not epsilon matching - which works because a tile-boundary clip produces bit-identical
coordinates on both sides. This supersedes 6d.3's guess that stitching "may have to be done
heuristically."

**5. Real style-attribute reality check** (counted directly, `map_tourist.xml`):
`margin` appears on **340** textsymbolizers (values: 2 ×228, 10 ×38, 5 ×27, 3 ×20, 1.5 ×16,
15 ×6, 6 ×3, 20 ×2) and 193 shieldsymbolizers - i.e. **most text symbolizers have no explicit
margin at all** and need a default. `repeat-distance` appears on 2199 (200 ×1422, 100 ×468,
300 ×166, 150 ×45, 500 ×44, 50 ×16, ...). **`label-position-tolerance` appears on
shieldsymbolizers ONLY (75 of them) and on ZERO textsymbolizers** - which means the wasm's
`GetLabelPositionTolerance() <= 0` fallback path found earlier (`max(spacing, textWidth) *
0.75`, .wat ~993456) is not an edge case at all: **it is always the path taken for text
labels**, and is the real meaning of `spacing` for them. That retroactively explains why
`spacing` looked repeat-ish (it does scale with how far a label may slide/search) without
being the repeat interval.

**6. The POI mapset has NO text symbolizers at all - Phase 7 is icons-only.** Counted in the
real `poi_multiset.xml` (19,569 bytes, vs `map_tourist.xml`'s 5.2 MB): 4 `<pointsymbolizer>`,
7 `<linesymbolizer>`, 3 `<polygonsymbolizer>`, 1 `<groupsymbolizer>`, **0 `<textsymbolizer>`**,
19 `<mapping>`s, 266 `<m>` entries, only ~14 distinct typeIds (documented in a comment at the
top of the file: 1 = point POI, 9 = point POI with rotation, 8/2 = paid variants, 3/4 =
invisible line/poly, 5/6/7 = line fills/casing/traffic, 10-13 = region/parcel polygons and
outlines). **So the POI text labels already visible on screen come from `map_tourist.xml`'s
own textsymbolizers, which this renderer already handles** - Phase 7 adds icons, not a second
text engine. Structure is otherwise *identical in shape* to `map_tourist.xml`
(`<mappings>/<mapping zoom dataGrid>/<m type symbolizerName>`), so `StyleReader`/`ZoomMapping`
/`TileRenderer`'s existing machinery is largely reusable - with one real difference:
**POI `dataGrid` = zoom − 1 with NO cap** (z2→1 … z20→19), unlike `map_tourist`'s cap at 16,
so the 16-cap must not be hardcoded in shared code.

**7. POI `.br4` tiles already decode correctly with the existing decoder** - verified, not
assumed: `Br4Decoder.exe debug hajveslezsku/z16/har_extracted/poi/online/v7/3/
15-18030-11127.br4 15` decodes 12 `typeId=1` `PointGeometry` features with real name strings
("Dohnálkův park", "Kaple Nanebevzetí Panny Marie", "Háj ve Slezsku - žst.", ...). No decoder
work is needed for Phase 7 at all. 1,246 real POI `.br4` files exist in the corpus.

**8. `resolvePoiIcon`'s input is FOUND - it's a numeric category attribute, not a string
prefix.** The `debug` command only prints attributes whose value is a non-empty **string**, so
every numeric attribute was invisible to it - which is why an earlier draft of this section
wrongly guessed the leading byte on each name string was the icon selector. A new
`Br4Decoder.exe poidump <file> <zoom>` command (prints EVERY attribute with its CLR type)
shows each POI feature actually carries **four** attributes:

| attrHash | type | meaning (inferred from real values) |
|---|---|---|
| `1923555355` | String | the POI name |
| **`2014561120`** | **Int64** | **category / icon id — the `resolvePoiIcon` input** |
| `3121074024` | UInt64 | constant `65536` across every feature seen (flags? scale?) |
| `3607263080` | UInt64 | large, unique per feature - a POI database id |

`2014561120` is confirmed as the category by two independent same-kind pairs matching exactly
in real data: "Háj ve Slezsku, centrum" and "Háj ve Slezsku, zdravotní středisko" (two bus
stops) both `6507`; "Pivnice Pod Hůrkou" and "Hostinec U Nádraží - Tipsport" (two pubs) both
`5329`. Other real values line up sensibly with their names: `1114` "Háj ve Slezsku - žst."
(railway station), `1214` chapel, `1234` park, `1453` naučná stezka, `5114` pošta, `5213`
knihovna/infocentrum. The values also look hierarchical (`11xx` transport, `12xx` sights,
`52xx/53xx` amenities), i.e. plausibly `group*100 + subtype`, **not verified**.

**9. RESOLVED 2026-08-28 - Phase 7 is NOT blocked. The icon mapping already exists in this
repo, in `ParserTest`.** The earlier conclusion ("needs a new HAR capture with POI icons
loading") was wrong: it looked only at `poi_multiset.xml`, the wasm JS glue and the tile corpus,
and missed that `ParserTest/Poi/` already implements the real lookup against the live API.

`PoiIconCatalog` fetches the FRPC method **`poiicons`** (empty args, same `/poiagg` endpoint
mapy.cz's own client uses via `SMap.POIServer.FRPC.getPOIParams`) and parses:
```
{ poiicon: [{id, width, height}, ...], poitype: [{id, icon_id}, ...], status, statusMessage }
```
`poitype[].id` is a POI **typeId**; `poitype[].icon_id` indexes `poiicon[].id`; that number is
the URL segment: `https://api.mapy.com/poiimg/icon/{icon_id}?scale=2`. So the chain is
**typeId -> icon_id -> PNG URL**, and it is already verified live (real 200 response, 183
markers).

**The `.br4` link is confirmed, not assumed.** `Br4Decoder.exe poidump` on a real POI tile
(`poi/online/v7/3/11-1124-693.br4`) shows attribute `2014561120` holding 5310, 5767, 5516, 5700
- the same numeric space as the catalog's typeIds - and the semantics line up exactly:

| typeId | `.br4` feature | live catalog entry | icon |
|---|---|---|---|
| 5310 | "Servis nákladních a osobních vozidel TQM" | "MOJEPNEU.CZ" | `icon/26` |
| 5516 | "Penzion Rajf" | "Penzion U Kostela" | `icon/49` |

Both are the same real-world category on each side (vehicle service; guesthouse), which is what
makes this a confirmation rather than a coincidence of ranges. **`2014561120` IS the POI typeId,
and `poiicons` is `resolvePoiIcon`.**

**Also found in the same dump - per-POI branded images.** Attribute `1827778371` is a String
holding a size-indexed URL list, e.g.
`20;https://d48-a.sdn.cz/...png?fl=res,20,20,1;40;...;80;...` - i.e. `size;url` triples at 20 /
40 / 80 px. Present on Kaufland and TQM, absent on "Penzion Rajf". So a POI may carry its own
logo which presumably overrides the category icon; the category icon is the fallback, not the
only source.

**10. POI name strings are LENGTH-PREFIXED, not corrupted (corrected 2026-08-28).** Previously
recorded as "two spurious leading characters". They are not spurious: the first is codepoint
`34`, and the second is the string's **UTF-8 byte length**. Verified against four real values
from `poidump`, including ones where byte length differs from character count because of Czech
diacritics - which is what makes this conclusive rather than a coincidence:

| value | chars | UTF-8 bytes | observed 2nd codepoint |
|---|---|---|---|
| `Servis nákladních a osobních vozidel TQM` | 40 | **43** | **43** |
| `Oční optika Visumed` | 19 | **21** | **21** |
| `Penzion Rajf` | 12 | 12 | 12 |
| `Kaufland` | 8 | 8 | 8 |

So the decoder is emitting a length prefix as if it were text. Trimming two leading chars
happens to work for short strings, but the correct fix is to consume the prefix as a length -
and a string of 256+ UTF-8 bytes would break the naive trim.
differently (a nested/length-prefixed form the current `DecodeString` doesn't unwrap). Minor
and easily handled (trim 2, or decode properly), but it must be handled or every POI label
would render with two junk leading characters.

#### 6d.7 — Honest scope caveat

"Matches mapy.cz perfectly" is the stated goal, but 6d.4's priority-order source and exact box
margins are real unknowns, not just unimplemented - full byte-for-byte agreement isn't
guaranteed without more `.wat` tracing than done so far (or possibly further tracing than is
practical at all, if priority derives from data not present in this project's style file at
all). Target **structurally correct and empirically calibrated** against real side-by-side
screenshots at each staging step above (same discipline as the rest of this project - measure,
don't assume a formula matches until a real screenshot confirms it), and treat "perfect" as the
asymptote to keep closing on, not a single implementable milestone.

### Phase 6d/7 implementation plan (2026-08-27) — collision core, then text, then POI icons

Written after the tracing pass recorded in 6d.6. Three stages, in this order, each
independently shippable and independently verifiable. **The ordering rationale**: the
collision core is generic (it never needs to know whether a collidable is text or an icon),
so building it first means cross-tile line assembly and POI icons both become *consumers* of
an existing system rather than each needing their own overlap logic. Building POI icons first
would mean building icon rendering with no collision to test it against - the same
"everything draws unconditionally" state text labels are in today.

---

#### Stage A — `CollisionIndex`: the generic collision core

**Goal**: nothing renders that shouldn't. Fixes the still-open nitpick #1 from early in this
session ("mapy.cz renders far fewer building numbers at the same zoom") and general
label-on-label overlap, including near tile seams.

**A1. Where it lives.** `MapRender.Shared/Label/CollisionIndex.cs` (+ `Collidable.cs`), in the
shared project - it must compile for WP8.1 Silverlight, so: no `ValueTuple`, no `System.
Numerics`, no LINQ in the hot path. Plain structs and arrays.

**A2. Data model — deliberately generic from day one.** A collidable is NOT a label:
```csharp
struct CollisionQuad { float X0,Y0, X1,Y1, X2,Y2, X3,Y3; }   // 4 screen-space corners, OBB
sealed class Collidable {
    CollisionQuad[] Boxes;      // >=1; a curved label needs several (see B3)
    float Margin;               // style `margin`, default per A6
    ulong StaticOrder;          // packed priority, see A4
    int Layer;                  // bitmask bit index (text / icon / shield / ...)
    int CanCollideWith;         // bitmask of layers this one actually tests against
    ulong RepeatTextHash;       // FNV-1a-64 of the resolved string, 0 = don't repeat-suppress
    float MinRepeatDistance;    // style `repeat-distance`
}
```
Mirrors the real `CCollisionInfo`'s own shape (`ECollisionLayer` + `TFlags` for
`IsCollisionFor`/`CanCollideWith` + `CCollisionGroup` + margin + repeat hash/distance), so
POI icons and shields later slot in as just another `Layer` value rather than a special case.
**Simplification taken deliberately**: the real engine's `CCollisionGroup` (a separate
grouping concept beyond layer flags) is NOT modelled in stage A - the layer bitmask alone
covers "which kinds may overlap which", and groups can be added later if a real case needs it.

**A3. Broadphase — a uniform bucket grid, NOT the real engine's quadtree.** Real mapy.cz uses
`Utils::Spatial::TQuadTree<TBoundingBox<float>>` (6d.6 item 3). A uniform grid over the
viewport (e.g. 64px cells, `List<int>[]` of candidate indices) is chosen instead: the viewport
is a small, fixed, known-size area with a roughly uniform label density, which is precisely
the case where a uniform grid matches or beats a quadtree while being far simpler and
allocation-light (a real concern on the phone). This is a **conscious deviation from the real
implementation, not an accident** - revisit only if profiling shows broadphase cost mattering,
which is unlikely relative to the glyph-drawing costs already measured in `perf.log`.

**A4. Ordering — port the real packing exactly** (6d.6 item 1), since it's cheap and removes
a whole class of "why did this label win" ambiguity later:
```csharp
static ulong PackStaticOrder(int orderLayer /*0..3*/, uint major, uint minor)
    => ((ulong)orderLayer << 62) | ((ulong)(major & 0x7FFFFFFF) << 31) | (minor & 0x7FFFFFFF);
```
Sort ascending; **lowest key placed first; first placement wins**. What to feed it initially,
given the real source of `major`/`minor` is still untraced: **`major` = the candidate's index
in the zoom's `<mapping>` draw-order list** (`ZoomMapping.Entries`, which this project already
walks in order for tile pixels), **`minor` = a per-candidate sequence number** for
determinism, and **`orderLayer` = 0** for everything until a reason to split appears.

**This placeholder is better-founded than "untraced" suggests**: the style file was searched
directly and contains **no priority/order/rank/z-index attribute anywhere** - `<m>` entries
carry exactly two attributes (`type`, `symbolizerName`, 22,572 of each and nothing else), and
no `<textsymbolizer>`/`<shieldsymbolizer>` attribute resembles a sort key either. So collision
priority **cannot** be read from per-symbolizer style data; the only ordering information the
style carries at all is the position of an `<m>` entry in its `<mapping>` list, which is
exactly what this placeholder uses. The remaining possibilities for what the real engine adds
on top are per-feature attribute data (an importance/rank field) or engine-hardcoded
per-category tiers (the 2-bit `ECollisionOrderLayer`) - both refinements on top of draw order,
not replacements for it. Flag it in code as empirically chosen, and revisit only if
side-by-side comparison shows mapy.cz consistently keeping a label this drops.

**A5. Narrowphase — SAT on the OBB, with margin along edge normals** (6d.6 item 2). Standard
2D SAT: for each of the (up to) 4 unique edge normals of the two quads, project both quads and
test for axis overlap; any separating axis ⇒ no collision. Apply `margin` by displacing each
edge outward along its unit normal before testing (matching `UpdateMarginVectors`), NOT by
inflating an AABB. Two boxes with different margins: use the larger, or sum them - **pick sum,
flag as unverified**, since the real behavior isn't traced and sum is the conservative choice.

**A6. Margin default.** Only 340 of 2450 textsymbolizers set `margin` (6d.6 item 5), and the
dominant explicit value is `2`. **Default to 2.0px when the attribute is absent** and parse
the real value when present. Needs `TextSymbolizer.Margin` + `StyleReader` parsing added -
currently not parsed at all.

**A7. API.**
```csharp
void Reset(int viewportWidth, int viewportHeight);   // per rebuild; reuses buffers
bool TryPlace(Collidable c);                          // false = rejected, caller skips drawing
```
`TryPlace` runs repeat-suppression (B4) then broadphase+SAT against everything already
accepted; on success inserts into the grid and returns true.

**A8. Where it plugs in.** `MainWindow.RefreshLabelsCore` already builds the full viewport
label list every rebuild - that is exactly the whole-viewport pass collision needs (as the
Pipeline section above always intended). Insert between candidate collection and drawing:
sort candidates by packed order → `TryPlace` each → only draw survivors. **No change to the
debounce/translate-during-drag machinery**, and it should *reduce* the measured rebuild cost
(fewer glyphs drawn), per remaining-work item 3 above.

**A9. Verification.** (a) A `Br4Decoder.exe collisiontest` unit-style command asserting SAT
directly against hand-computed cases: two identical squares overlap; the same two separated
by > margin do not; a 45°-rotated square vs an axis-aligned one overlaps where a naive AABB
test would also say yes AND correctly *misses* in a case where AABBs would falsely collide
(that last one is the real proof the OBB path works, not the AABB path). (b) Real screenshot
at z17 over the dense Háj ve Slezsku area: house-number density must visibly drop toward
mapy.cz's, with no label rendered on top of another. (c) `perf.log` before/after - rebuild
time should go DOWN.

---

#### Stage A/B1-B5 — actual outcome (2026-08-28): DONE and verified with real numbers, B6 (repeat-distance calibration) still open

Built exactly as scoped above, plus B1/B2/B3/B4 from Stage B below (point labels AND curved-
label instances both now go through `CollisionIndex`, including repeat-distance suppression) -
B5 (`LinkedLines` cross-tile assembly) is the one piece of Stage B **not yet done**.

- `MapRender.Shared/Label/Collidable.cs` (`CollisionQuad`, `Collidable`) and
  `CollisionIndex.cs` (uniform bucket grid + SAT, `PackStaticOrder`, `TryPlace`) - built
  exactly as designed in A1-A7, no deviations.
- `Br4Decoder.exe collisiontest` (A9a) - **4/4 real hand-computed cases pass**, including the
  proof case (two convex shapes whose AABBs overlap but whose true SAT-tested rotated shapes
  do not - the case that actually distinguishes a real OBB implementation from a
  disguised-as-OBB AABB check).
- `TextSymbolizer.Margin`/`LabelCandidate.Margin`/`.DrawOrderIndex` added and wired through
  `StyleReader`/`TileRenderer` (the `<mapping>` entry-index counter feeding `DrawOrderIndex`,
  since - per §6d.6 item 8 - the style has no real priority attribute to use instead).
  `Br4Decoder/Fnv1a64.cs` added (real FNV-1a-64, confirmed exact against the same algorithm
  `MapControl::LinkedLines::ComputeCollectionPartHash` uses - see §6d.6 item 4) for
  `RepeatTextHash`.
- `MainWindow.RefreshLabelsCore` (B1/B2): point labels now build their exact axis-aligned quad
  (reusing `MakeFormattedText`'s real metrics - no separate estimation step needed, confirming
  B1's prediction that the exact box was already available for free) and call
  `CollisionIndex.TryPlace` before drawing; rejected labels are simply skipped.
- `PlaceCurvedInstance` (B3/B4): restructured into "compute every glyph's transform + a
  per-glyph `CollisionQuad` from its cached geometry's `Bounds`, THEN test the whole repeat
  instance as one `Collidable`, THEN draw only on acceptance" - a genuine one-collidable-
  per-repeat-instance design (not per-line), so a crowded area can drop individual repeat
  instances of a road name rather than an all-or-nothing decision. Repeat-distance suppression
  (B4) implemented as a distinct pre-SAT check inside `TryPlace`, keyed by `RepeatTextHash`
  (FNV-1a-64 of the label text).

**Verified with real numbers, not assumed** (`perf.log`, a real dense rebuild over the same
Háj ve Slezsku area used throughout this session's testing) - this is a genuinely large,
two-sided win, fixing both the correctness nitpick AND performance in the same change,
confirming §6d.5's prediction that the collision index would also be "a real performance
lever, not just a visual-correctness one":

| | before Stage A | after Stage A |
|---|---|---|
| point candidates → drawn | 715 → 715 (all) | 715 → **169** (546 rejected) |
| curved line-features → repeat instances placed | 325 → ~148 (uncapped-ish) | 325 → **125** (424 instance-attempts rejected) |
| total glyphs drawn | ~3,201-6,223 (varied by view) | **1,243** |
| `drawTextCalls` | 14,728-28,830 | **421** |
| rebuild time | 1,258-2,775ms | **661ms** |
| `bitmapRender` | 271-558ms | **191ms** |

Screenshot verification (A9b) was **attempted but not obtainable this session** - the sandbox's
`CopyFromScreen` returns a flat, uniform color for the entire physical screen (not just the
app window), confirmed by also capturing the full desktop and getting the same flat result -
a real environment limitation, not an app bug. Deferred to whenever a session with real screen
capture is available; the numeric evidence above (546/715 point labels and 424/549 curved
instances now correctly suppressed) is strong independent confirmation of the same underlying
fix, consistent with this project's stated preference for numeric verification over eyeballing
wherever both are available.

**B5 (cross-tile line assembly) - DONE, verified with real numbers, one deliberate deviation
from the real engine's exact-hash approach:**

- **Exactness verified FIRST, not assumed** - a new `Br4Decoder.exe linestitchtest <dataZ>
  <x1> <y1> <x2> <y2>` command decodes two real adjacent data tiles (`16-36062-22255.br4` /
  `16-36063-22255.br4`, the tiles backing "Pod Ostrou hůrkou"'s own display-tile span), converts
  every line endpoint to world Mercator meters, and reports the closest same-typeId cross-tile
  endpoint pairs. Real result: **0.000000m distance** for every genuine shared-boundary
  crossing (typeId 4665 - street names - included), confirming B5's prerequisite exactly as
  the plan said to check before building on it.
- **`LabelCandidate.Polyline` changed from per-tile-local to GLOBAL display-tile pixel space**
  (`displayX*OutputSize + local`) - `TileRenderer.DrawFeatures` now threads `displayX`/
  `displayY` through for this (Point kind's X/Y deliberately left local - it never needed
  cross-tile merging). This alone is what makes fragments from different tiles comparable at
  all.
- **`MapRender.Shared/Label/LineAssembler.cs`** - groups Line-kind candidates by
  `(DrawOrderIndex, Text)`, then greedily chain-merges fragments whose endpoints coincide
  (within a small pixel epsilon) into one continuous polyline per real road, reusing the
  group's shared symbolizer metadata.
- **One deliberate, documented deviation from the real engine**: matching by a small pixel
  EPSILON (0.5px), not the real `ComputeCollectionPartHash`'s exact FNV-1a-64 hash - because
  by the time a point reaches `LabelCandidate.Polyline` it's been through several `float`
  Matrix/transform hops since the double-precision world coordinate verified exact above, so
  bit-exact float equality isn't safe to assume even though the underlying world coordinates
  are. A second deliberate simplification: assembly re-runs fresh every `RefreshLabelsCore`
  rebuild from the currently-active tile set, rather than porting the real engine's persistent
  incremental `RegisterLinePart`/`ReleaseLinePart` registry - consistent with how this viewer
  already rebuilds its whole label set from scratch every debounced pass, and far simpler than
  a real incremental cache would have been for a desktop dev tool at this scale.

**Verified with real numbers** (`perf.log`, same real dense area, immediately after Stage
A/B1-B4's own numbers above - a direct next measurement on top of them, not a fresh baseline):

| | before B5 (A/B1-B4 only) | after B5 |
|---|---|---|
| curved candidates (raw fragments → assembled chains) | 325 (raw per-tile fragments) | **61** (assembled chains - a ~5.3x reduction, direct proof merging is happening) |
| curved instances placed | 125 | 62 |
| glyphs drawn | 1,243 | **518** |
| rebuild time | 661ms | **485ms** |

The 325→61 collapse is the real signature of success: far fewer, longer candidates instead of
many short per-tile-clipped fragments, with total glyph/draw volume dropping further as
duplicate per-tile repeat instances stopped being independently (mis)placed. Regression-
checked: `collisiontest` (4/4 still pass), `labeltest` (still decodes/collects correctly,
lengths unchanged to within float rounding), app launches and remains `Responding=True` through
a real rebuild and a simulated pan gesture, no crash/exception.

**Real bug found and fixed immediately after shipping B5, via a real user screenshot: upside-
down text on "Pod Ostrou hůrkou" and "Hrabyňka" (a winding river), even at 0° rotation.** Root
cause: the reading-direction flip (`if (chord.X < 0) screenPts.Reverse()`) was decided ONCE for
the WHOLE line's start-to-end chord, in `DrawCurvedLabel`. That was safe before B5, when a line
was always a short single-tile fragment whose local tangent essentially always matched its own
overall chord - but B5 can now merge many tiles into one long, WINDING chain (a curving road, a
meandering river), and one repeat instance's own local placement window (`startArc` ..
`startArc+textLength`) can point opposite to the CHAIN's overall chord even while that overall
chord still points rightward. **Fixed by moving the flip decision from `DrawCurvedLabel` (whole
chain) into `PlaceCurvedInstance` (this instance's own local sub-arc)** - compute the point at
`startArc` and at `startArc+textLength`, and if THAT local chord points left, walk this
instance's glyphs from the other end (decreasing arc-length instead of increasing), flipping
each glyph's tangent angle by 180° so it still faces its actual reading direction rather than
the path's raw forward-tangent direction. `MaxCharAngleDeltaDegrees` rejection is unaffected
(both compared angles get the same 180° added, so their difference is unchanged). Verified: app
still launches, produces a real rebuild (60 assembled chains, 57 instances placed - close to
B5's own numbers, the small delta expected since some instances that read backward are now
correctly walked instead of silently upside-down), remains `Responding=True`, no crash. Not yet
re-confirmed with a real screenshot (this session's sandbox couldn't capture one - see Stage
A/B1-B4's own note on the same limitation) - worth a visual spot-check next session.

**Second real bug found and fixed, also a direct consequence of B5: street/river names
"jitter" (drift/reposition) while panning, even over tiles that were already fully loaded and
unchanged.** First attempt (superseded, see below): a "canonicalize chain direction + fixed-
step-from-a-stable-origin" workaround, reasoned as a pragmatic stand-in for the real engine's
persistent `LinkedLines` registry. The user then asked the exact right follow-up question -
"doesn't mapy.cz need to load extra tiles out of screen to get the whole data for the
assembler?" - which doesn't hold up (the real engine has the identical "only whatever's
currently loaded" constraint), which prompted actually reading the relevant real .wat/.dcmp
functions instead of reasoning from the architecture name alone.

**Ground truth, from `MapControl::Anchors::CAnchorGeometryUpdater::GenerateMissingAnchors`
(func5545 in the `.dcmp`)**: the real engine does NOT compute repeat anchors over a road's
whole assembled/merged length at all. It loops over a `CMultipartLine`'s individual PARTS and
calls, per part: `CLineAnchorStorage::GenerateRepeatAnchors(step,
CMultipartLine::GetLinePartLength(list, partIndex))` - each part gets its own repeat-anchor set,
computed from THAT PART's own length alone. The WHOLE assembled line's length
(`CMultipartLine`'s own tracked total, field offset 16) is used for exactly ONE other thing: the
single-anchor path taken when no repeat is configured (`SetAnchorRepeatCfg`'s field-116 "step
too small" flag, `c < 1.0f`) - `GetPosAtDistance(totalLength * 0.5)`, i.e. one label centered on
the whole road. So the real engine's own split is: **repeat mode -> per-PART anchors from that
part's own fixed length; single mode -> one anchor from the whole merged line's length.** This
is *why* it's pan-stable for the repeat case specifically: a tile's own decoded fragment length
never changes just because some unrelated tile loaded or evicted elsewhere on the same road -
no persistent/incremental registry is even needed for ANCHOR POSITIONING to be stable, only for
collision/dedup bookkeeping across parts (which this project already has, via
`CollisionIndex`'s repeat-distance suppression - see §6d.4/Collidable.MinRepeatDistance).

**First attempt at matching this was WRONG in an important way, and the user caught it with
three concrete symptoms** (screenshots): (1) a road ("Cukrovarská") showing a blank spot near
the view edge where another instance appeared once panned toward centre, (2) house numbers
"appearing in and out constantly", (3) most trail/bike-route names not rendering at all. That
attempt had `RefreshLabelsCore` split Line-kind candidates by `RepeatDistance > 0` and draw
repeating labels straight from their RAW, unmerged per-tile fragments, bypassing
`LineAssembler` entirely. Two things were wrong with it:

- **Anchors are per part, but the TEXT is not.** `CMultipartLine::GetNextSegment`/
  `GetPrevSegment` (func5500/5501) walk a single flat segment array spanning the WHOLE
  multipart line - segment indices are global across the chain, not part-local - so glyph
  layout crosses part boundaries freely. `CCollisionObjectOnLine::GetLineParts<CTextOnLine>`
  (func6217) confirms the shape of it: it walks the part chain in both directions
  (`GetPrevPart`/`GetNextPart`), pairing each part with its own shared anchor storage, and
  hands the whole chain to the geometry updater. So the real engine anchors per part and lays
  text along the chain. Confining the text to one tile-clipped fragment (the `textLength >
  totalLength` reject) is what made long trail/cycle-route names vanish - their name is simply
  longer than one tile's fragment - and what produced Cukrovarská's edge-adjacent gap.
- **Collision arbitration order was never stable in the first place** (this one predates the
  per-part work and is the direct cause of symptom 2). `CollisionIndex.TryPlace` is greedy in
  CALL order - its own doc comment says callers must feed it candidates in ascending
  `StaticOrder` - but `RefreshLabelsCore` called it inline while walking the `_activeTiles`
  Dictionary, and derived each candidate's `minor` priority from a counter incremented in that
  same walk. Dictionary enumeration order is not stable as entries are added/evicted, so the
  same on-screen label set got arbitrated in a different order, with different priorities, on
  consecutive rebuilds - a different winner each time. The real engine does the opposite: it
  SORTS every collision object and resolves in sorted order, via an explicit introsort over
  `CCollisionObject::CollisionOrderComparator` (func3237 - compares static order field 8, then
  dynamic order field 16, then the object addresses). Its `minor` is content-derived too, not
  visit-ordered: `CPointPoiRenderObject::UpdateDynamicCollisionOrder` (func6510) feeds it
  `CSameMarkPoiGroup::GetPoiOrder(poiId, ...)`, keyed off the POI's stable id.

**Actually fixed (2026-08-28)**, four changes:
1. `LineAssembler` assembles ALL line labels again (both modes need the chain), and now keeps
   each chain's **part boundaries** - `LabelCandidate.PartVertexStarts`, this project's
   `CMultipartLine` equivalent. It builds chains as an ordered list of oriented parts and
   flattens at the end, so boundaries survive prepends/reversals.
2. `ComputeAnchorArcs` implements the real two-mode split: `RepeatDistance <= 0` -> one anchor
   at the whole chain's centre; otherwise `GenerateRepeatAnchors(step, partLength)` **per
   part**, each anchor returned as a whole-chain arc (`partStart + localOffset`). Anchors are
   therefore pan-stable by construction: an anchor sits at a fixed offset inside a fixed part,
   so a part loading/evicting elsewhere shifts the chain's arc origin and this anchor's arc
   coordinate by exactly the same amount, leaving the world position unchanged.
3. Text is laid out along the WHOLE chain and may cross part boundaries; the fit test and the
   start-arc clamp are against the chain, not the part.
4. **Sorted collision pass with stable identity.** `RefreshLabelsCore` now collects every
   candidate (point and curved) as a `PendingLabel`, sorts by `(StaticOrder, stable-hash
   tiebreak)`, then places and draws in that order - the real engine's own design.
   `minor` comes from `StableLabelHash(text, globalX, globalY)`: the label's GLOBAL map
   position, which doesn't move when the view pans. Collecting first also removed a duplicated
   `FormattedText` layout per point label (it used to be built once for the collision quad and
   again to draw), and curved instances build their `GeometryGroup` only if they win, so
   rejected ones (roughly half) no longer pay for it.

Also fixed while in there: `CollisionIndex`'s broadphase inflates its grid query by
`MinRepeatDistance` when repeat-suppression applies. Suppression rejects a same-text sibling
whose centre is within that distance, but a sibling that far away need not share a grid cell -
so suppression previously fired or didn't depending on incidental cell alignment.

**Verified**: `collisiontest` extended with a fifth case that tests exactly the property that
was broken - the same candidate set presented in three different input orders must produce an
identical accepted set (non-trivially: it accepts 3 of 6 and rejects 3). **5/5 pass.** Real
run: `point=180ms/715cand(-540collide) curved=203ms/58cand(108placed,-421collide) glyphs=977`
- 58 assembled chains (merging restored), and curved instances placed went 57 -> **108** with
glyphs 546 -> **977**, i.e. the long trail/route names that had disappeared are rendering
again.

> **FLICKER: root-caused and fixed in a follow-up pass - see
> [`WASM-LABEL-PIPELINE.md`](WASM-LABEL-PIPELINE.md) §11 for what was ported and the measured
> proof (three scripted pan gestures now produce three `REUSED` passes with byte-identical
> output). The paragraph below records the state BEFORE that follow-up and is kept because the
> diagnosis in it is what led to the fix.**
>
> **FLICKER IS STILL NOT FIXED** (user-confirmed after this change: "both house numbers and the
> text is still flickering"). The trail-name and Cukrovarská-gap halves of the report ARE fixed
> by the per-part/chain-layout work above, and the ordering instability was real and worth
> fixing, but ordering was not the whole cause. A proper end-to-end reverse-engineering of the
> real engine's label pipeline was then done and written up in
> **[`WASM-LABEL-PIPELINE.md`](WASM-LABEL-PIPELINE.md)** - read that before touching this area
> again. Summary of what it establishes: the real renderer never re-decides placement for the
> live view. It resolves collisions off-thread into a versioned `CCollisionScene`, hashes the
> scene config, **discards the new scene entirely when the hash is unchanged**, and otherwise
> migrates old->new by pointer diff so objects present in both are never re-arbitrated, with a
> 200 ms per-anchor cross-fade for the ones that do change. Our renderer instead re-arbitrates
> everything from scratch every rebuild, in live screen space (so borderline pairs flip on
> sub-pixel pan - the likely specific cause for house numbers), with no persistence, no
> unchanged-input short-circuit and no fade. The next step is therefore not another local
> tweak but porting that structure: persistent candidate identity across rebuilds, a config-hash
> short-circuit, and carry-over of candidates present in both passes.

Clean build, app launches, real rebuild
completes, `Responding=True`, no crash. Not yet
visually spot-checked pan-to-pan (same sandbox screenshot limitation noted throughout this
session) - but this fix is no longer a reasoned-from-first-principles workaround, it's a direct
port of the real engine's own per-part algorithm, verified against its actual disassembly.

**Still open**: B6 (`repeat-distance` unit calibration) - now actually measurable correctly for
the first time, since there's one assembled candidate per real road instead of N duplicated-
per-tile ones, exactly as B5's own sequencing rationale predicted. Needs 2-3 real zoom levels
compared against real mapy.cz screenshots to solve for the reference-zoom/unit conversion
empirically (see §6d.2) - not yet started. Stage C (POI icons) remains blocked on the
HAR-capture prerequisite from §6d.6 items 8-9.

#### Stage B — routing the text engines through collision, and cross-tile line assembly

**B1. Box estimation for point labels.** `MakeFormattedText` already produces exact
`Width`/`Height` before drawing, and the anchor offsets (`HorizontalAnchorOffset`/
`VerticalAnchorOffset`) are already computed - so an exact axis-aligned quad is available for
free, no estimation needed. (The Pipeline's original `GlyphMetrics`-estimate design was
written for a software rasterizer that this project never built - see the 6c deviation note.)

**B2. Point labels through collision.** In `DrawPointLabel`'s caller: build the quad, call
`TryPlace`, skip drawing on rejection. This alone is what fixes the house-number nitpick.
`label-position-tolerance` (letting a rejected label slide and retry) is **explicitly NOT
implemented for text** - 6d.6 item 5 proved the attribute never appears on a real
textsymbolizer, so the correct behavior for text is simply "collide ⇒ drop".

**B3. Curved labels through collision.** A curved label is not one rect - use **one quad per
character** (the per-glyph position/angle already computed in `PlaceCurvedInstance`), all
registered as one `Collidable` with multiple `Boxes`. This matches `CCollisionInfo`'s own
multi-`AddBox` design (6d.6 item 2) and is why `Collidable.Boxes` is an array. Reject the
whole instance if any box collides - do not place a partial label. **Order matters**: place
each repeat instance as its own `Collidable` so a crowded area drops some instances rather
than the whole road name.

**B4. `repeat-distance` suppression - the second, independent use of the attribute.** Per
6d.4/6d.6: `CCollisionInfo` carries both `GetRepeatTextHash()` and `GetMinRepeatDistance()`,
and `CCollisionScene::IsRepeatDistanceCollision` queries the same quadtree separately from
`IsCollision`. So implement as a *distinct* check inside `TryPlace`, before the SAT pass:
reject if an already-placed collidable with the **same `RepeatTextHash`** has a box within
`MinRepeatDistance` (centre-to-centre). Use **FNV-1a 64-bit** for the text hash to match the
real engine's own hashing (6d.6 item 4 confirms FNV-1a-64 is what this codebase's
counterpart uses; note it is NOT the FNV-1 32-bit used for attribute *names*). This is what
suppresses "the same street name three times in one screen" independently of whether the
anchors were generated correctly.

**B5. Cross-tile line assembly — port `LinkedLines`** (6d.6 item 4). This is the fix for
"repeats every tile", and it is now a *port*, not an invention:
- Key each line fragment by `ComputeCollectionPartHash`'s real inputs: **FNV-1a-64 over the
  endpoint's exact coordinates** (in a *stable* space - world/Mercator or data-file-local with
  known offsets, NOT display-tile-local pixels, which differ per tile and would never match)
  plus the feature's attribute values. Two fragments whose shared endpoint hashes agree and
  whose attribute hash agrees are the same road.
- Maintain a `LineCollection` per (attribute-hash) with `FindStartPoint`/`FindEndPoint`/
  `MergeLines` equivalents - a doubly-linked chain of parts, merged as neighbours arrive.
- Cache keyed by **data file**, not display tile (one `.br4` backs a 2×2 display-tile block).
- Run 6d.1's `GenerateRepeatAnchors` **once on the assembled line's full length**, then clip
  the resulting anchors (not the geometry) to the viewport.
- **Verify the exactness assumption first, before building on it**: dump the endpoint
  coordinates of the same road's fragments from two adjacent real `.br4` files and confirm
  they are bit-identical in a shared space. If they are not, fall back to an epsilon match and
  record that as a real deviation. Do not assume - this is exactly the class of assumption
  that already cost a revert once this session (6d.2).

**B6. Then, and only then, 6d.2's `repeat-distance` calibration** - with one assembled line
per road there is finally a single correct anchor set to compare against real mapy.cz
screenshots at 2-3 zooms, which is what makes solving for the zoom-numbering constant
meaningful rather than measuring duplicate-per-tile artifacts.

**B7. Verification.** Real side-by-side screenshots at z16/z17/z18 over the same area: each
road name appears a *small* number of times across its whole length (not once per tile), never
overlapping another label, single-instance roads centred. Plus `perf.log` re-measured.

---

#### Stage C — POI icons (Phase 7)

Materially smaller than previously scoped, because of 6d.6 items 6 and 7: **no decoder work,
no second text engine, no new collision system** - the `.br4` tiles already decode, the labels
already render from `map_tourist.xml`, and collision already exists by this stage.

**C1. What's actually needed.**
- **A second style catalog.** `poi_multiset.xml` is 19.5 KB with the same
  `<mappings>/<mapping zoom dataGrid>/<m type symbolizerName>` shape - extend `StyleReader` to
  parse `<pointsymbolizer>` and `<groupsymbolizer>` (new; the line/polygon ones map onto
  existing symbolizer classes), and **do not hardcode `map_tourist`'s dataGrid≤16 cap**, since
  POI runs uncapped to 19.
- **A second tile source.** `poi/online/v7/{set}/{z}-{x}-{y}.br4`. `FileTileStore` currently
  *prefers* `/wasm/tiles/` specifically to avoid the real filename-collision bug documented in
  Phase 3c - so this needs an explicit "POI mapset" lookup path, not a relaxation of that
  preference, or that bug returns.
- **Icon resolution.** `imgSrc="func://resolvePoiIcon"` is a function reference, not a static
  key - the icon is chosen from feature data. **The input is known** (6d.6 item 8): the
  Int64 attribute `2014561120`, a category id (confirmed by same-category features sharing a
  value). **What is missing is the id→icon-file mapping and the icon PNGs themselves** - not
  present in `poi_multiset.xml`, not in the wasm JS glue, and not in the local corpus
  **RESOLVED (6d.6 item 9, corrected 2026-08-28) - no HAR capture needed.** The `.br4`
  attribute IS the POI typeId (confirmed by semantic match against live data), and
  `ParserTest/Poi/PoiIconCatalog` already implements the real mapping: FRPC method `poiicons`
  -> `poitype[].id (typeId) -> poitype[].icon_id -> poiicon[].id` ->
  `https://api.mapy.com/poiimg/icon/{icon_id}?scale=2`. Stage C's remaining work is to lift that
  client out of `ParserTest` into shared code, cache the catalog and the icon PNGs, and blit
  them. Note also attribute `1827778371`: a per-POI branded image URL list
  (`size;url` triples at 20/40/80 px) that overrides the category icon where present.
- **String prefix.** POI name strings decode with two spurious leading characters
  (6d.6 item 10) - must be trimmed/decoded properly or every POI label shows junk.
- **Rendering.** Upright, screen-space, in the same overlay pass as point labels (a sprite
  blit rather than glyphs); `type="9"` additionally applies `transform="rotate(RotateDeg)"`
  from a feature attribute.

**C2. Collision integration - the payoff for building Stage A generically.** A POI icon
registers as a `Collidable` with its own `Layer` bit and a single quad (its sprite bounds +
margin). Because text labels are already in the same index by this point, icon-vs-text
suppression works with **no new collision code at all** - only a new `Layer` constant and the
right `CanCollideWith` mask. This is exactly why Stage A must not be written text-specifically.

**C3. Verification.** Render a real POI tile alongside `map_tourist` content in
`MapRender.TestApp` behind its own toggle (matching the existing Hillshade/Slope toggles);
confirm no crash from assuming a single symbolizer catalog anywhere in shared code; confirm an
icon and a text label competing for the same spot resolve through the shared index rather than
overlapping.

---

#### Sequencing summary

| stage | fixes | depends on | real unknowns remaining |
|---|---|---|---|
| A - `CollisionIndex` | too many house numbers; label-on-label overlap | nothing | what refines `major`/`minor` beyond draw order (low risk - style has no priority attribute at all, so draw order is the only style-carried signal) |
| B - text through collision + `LinkedLines` | "repeats every tile"; duplicate names | A | are cross-tile endpoints bit-identical? (verify first, B5) |
| B6 - `repeat-distance` calibration | repeat density vs. real mapy.cz | B | zoom-numbering constant (6d.2) |
| C - POI icons | missing POI icons entirely | A (for collision) — **no longer blocked**; mapping resolved via `poiicons` (6d.6 item 9) | icon caching strategy; branded per-POI images (`1827778371`) vs category icon precedence |

Each stage ends with a real side-by-side screenshot comparison against mapy.cz plus a
`perf.log` re-measure - per this project's established standard, and per the lesson recorded in
6c's remaining-work item 4: measure, don't assume a plausible-sounding change worked.

### Phase 6a — actual outcome: DONE, verified end-to-end with real screenshots

Built as staged: font-store bundling + upright engine + no halo/wrap/collision, real fonts,
city names on screen. Concretely, not `StbTrueTypeSharp`/`GlyphMetrics`/`GlyphCache`/
`FontStore` as originally planned for 6a - those are the CURVED engine's dependencies
(6c+, not built yet); the upright engine needs none of that, just a real `FontFamily`, so 6a
turned out lighter than the original staging implied. Real deviations from the original
design, all deliberate simplifications not gaps:

- **`TextSymbolizer`** (`MapRender.Shared/Style/Symbolizer.cs`) replaces `SkippedSymbolizer`
  for `<textsymbolizer>` specifically (`<shieldsymbolizer>` still uses `SkippedSymbolizer` -
  shields are 6b). Parses face/fontset resolution, size, fill, dx/dy (as
  `AttributeOrConstant` - see below), alignment, halo/wrap attributes (parsed now, not yet
  acted on, so 6b doesn't need a second style-parsing pass). **Verified against the real
  file**: `Br4Decoder.exe style`'s symbolizer-kind counts now show exactly 2450
  `TextSymbolizer` + 245 `SkippedSymbolizer`, matching the plan's own real counts precisely.
- **`LabelTemplate`** (`MapRender.Shared/Style/LabelTemplate.cs`) resolves a textsymbolizer's
  inner-text label expression (e.g. `[text2]`, `[name] `) against one feature's decoded
  attributes via the same confirmed FNV-1 hashing `OffsetExpression` uses. Only the PRIMARY
  run is captured - a nested `<format>` rich-text run (132/2695 real symbolizers) is parsed
  past but not captured, deferred to 6b as planned, not silently broken.
- **`AttributeOrConstant`** (`MapRender.Shared/Style/AttributeOrConstant.cs`) - new, smaller
  sibling to `OffsetExpression` for the plain "constant, or a bare per-feature attribute
  reference" case real `dx`/`dy` values sometimes use (confirmed real: `dy="dy"` - not a
  number, the whole string names the attribute to read the value from).
  `OffsetExpression`'s linear-formula grammar (`coefficient*attrName` terms) doesn't cover
  this simpler case at all (a bare attribute name never matches its number-required regex).
- **`LabelCandidate`** (new `MapRender.Shared/Label/` folder) - one resolved label, position
  already in the display tile's own 0..256 pixel space (`TileTransform.Apply` output minus
  `Margin`, matching every other drawn feature's convention).
- **`TileRenderer.Render`** gained an 8-arg overload (`out List<LabelCandidate> labels`) -
  the 5/6/7-arg overloads still work unchanged (delegate through, discarding labels), so
  every existing caller (`hillshadetest`, `rendercheck`, etc.) needed zero changes.
  `DrawFeatures` collects candidates for `TextSymbolizer` + `PointGeometry` matches; **nothing
  is drawn into the tile bitmap at all** - text stays entirely out of the cached pixel path,
  as designed. A real filter was needed and added: `ComputeCoverSet` intentionally
  over-fetches data tiles (a coarser dataZoom tile commonly spans a much bigger area than one
  display tile), so a real feature's anchor can legitimately land far outside this specific
  tile's footprint - discovered via `labeltest`'s first real run (a city-name label at
  Y≈-477 in a 352px buffer). Fixed by skipping candidates outside the render buffer's own
  bounds, exactly mirroring how an out-of-bounds polygon/line already just doesn't rasterize
  any visible pixels after `CropCenter` - the tile that actually contains the feature collects
  its own copy independently.
- **`WpfFontStore`** (`MapRender.TestApp`, platform-specific) resolves a face name to a real
  `FontFamily` loaded directly from the real extracted `.ttf` file on disk (same
  `Directory.GetFiles` search pattern `FileTileStore` already uses, matching real disk
  filenames' literal `%20`-encoded spaces) - not a system-font substitute, so labels use the
  real map fonts. Falls back to Segoe UI gracefully if a face file genuinely isn't found
  locally, never crashes. This is deliberately the simple desktop-viewer version (direct file
  load); the real WP8.1 target needs fonts bundled as build-time `Content` + a pack URI
  instead, per the original design - genuinely platform-specific, still Phase 5's job.
- **`MainWindow`** collects labels alongside a tile's pixels (same `LoadTile` continuation
  hillshade already uses), keeps them in `_activeLabels` (evicted in lockstep with
  `_activeTiles`, same pattern as `_activeRawVectorPixels`), and a new `RefreshLabels()`
  (called from `UpdateTiles` - i.e. after every pan/zoom/rotate) rebuilds `PinCanvas`'s
  `TextBlock` children from scratch each time. Simple rebuild-every-call, not element pooling
  (the original design's `IUprightLabelHost` add/update/remove pooling) - a real, deliberate
  simplification acceptable at this desktop tile-count scale; pooling is real future work once
  this needs to handle continuous panning at phone scale.
- **Rotation-aware label positioning - the part directly answering the user's question about
  labels staying upright under rotation.** `PinCanvas` is never rotated (by design, since
  Phase 3c), so each label's SCREEN POSITION (not just its upright orientation) has to be
  computed by rotating its map-local anchor around the viewport center by the current
  `_rotationDegrees` - the exact forward counterpart (`RotateMapToScreen`, trivially
  `RotateScreenToMap` with the angle negated) of the mouse-drag fix's inverse rotation helper.
  **Verified visually, not just by inspection**: a real screenshot at `rot=90°` (captured via
  PowerShell UI Automation driving the actual "Rotate +15°" button, not a mock) shows every
  label - "Dohnálkův park", "Nanebevzetí Panny Marie", "Háj ve Slezsku", house numbers - still
  upright AND still correctly positioned over their rotated map features (the park label still
  sits exactly over the now-rotated green park polygon).
- **No collision detection at all** (Phase 6d, not built) - overlapping labels are expected
  and visible in the real screenshots (e.g. dense house-number clusters), not a bug.

**What's still not built, honestly (as of Phase 6a)**: halo rendering, `<format>` rich-text
runs, real alignment, wrapping, shields, the curved/line-following engine entirely, the
shared `CollisionIndex`, `orientation="angle"` data-driven rotation, and element pooling -
see the next section for which of these Phase 6b/6c then closed.

### Phase 6b/6c — actual outcome: DONE (halo/wrap/alignment + the curved engine), verified
### end-to-end with real screenshots including four real user-reported nitpicks fixed

**6b (upright engine: halo, wrapping, real alignment) - closes 3 of 4 real-use nitpicks
reported against Phase 6a's screenshots** (missing halo, no line-wrapping on long names,
wrong anchor position on some labels):
- **Halo**: implemented exactly as originally designed - 8 offset copies of the label in
  `halo-fill`, at compass-direction offsets scaled by `halo-radius`, drawn behind one real
  fill-color copy on top. No per-glyph outline geometry needed on either engine.
- **Wrapping**: native `TextBlock.TextWrapping`/`Width`/`TextAlignment` at the real
  `wrap-width` (now carried onto `LabelCandidate`) - genuinely free once the attribute is
  wired through, WPF does the line-breaking.
- **Real alignment**: `vertical-alignment`/`horizontal-alignment` (top/bottom/middle,
  left/right/middle) now compute a real anchor offset (`HorizontalAnchorOffset`/
  `VerticalAnchorOffset`) instead of Phase 6a's always-centered placement - this is the
  direct fix for the "Háj ve Slezsku - žst. needs to shift left" nitpick. `TextSymbolizer`'s
  already-parsed `VerticalAlignment`/`HorizontalAlignment`/`HaloFill`/`HaloRadius`/
  `WrapWidth` fields (deliberately captured early in Phase 6a specifically so this pass
  wouldn't need a second style-parsing pass) are now actually carried onto `LabelCandidate`
  and used - Phase 6a's own gap-list already named this ("parsed onto TextSymbolizer, never
  carried through to LabelCandidate") as the concrete blocker, now closed.
- The 4th nitpick (all house numbers rendering unconditionally, unlike real mapy.cz which
  visibly filters most of them at the same zoom) is **not** fixed by 6b - that's the shared
  `CollisionIndex`, Phase 6d, still not built. Documented as a known, correctly-diagnosed gap,
  not silently ignored.

**6c (curved/line-following engine: road, bike-trail, and hiking-trail names) - a real
architecture deviation from the original design, and a real bug found and fixed along the
way:**
- **`TileRenderer`** now collects Line-geometry `TextSymbolizer` matches too (previously
  Point-only) - `LabelCandidate` gained a `Kind` (`Point`/`Line`), a `Polyline` (tile-pixel
  space, same convention as Point's `X`/`Y`), and the real `max-char-angle-delta`/`spacing`
  attributes (now parsed onto `TextSymbolizer`, confirmed real values seen: 30-50° angle
  tolerance, 100-1000px spacing depending on feature type - e.g. local streets use 50°/100px,
  a real `nazev-udoli-hrbetu-na-linii` ridge/valley-name symbolizer uses 50°/450-1000px).
  Verified via `labeltest` against real data: real street names ("Na Hájku", "Sokolská"), a
  real river ("Hrabyňka"), and a real cycling route ("Radegast Slezsko") all collected with
  correct per-symbolizer angle/spacing values, not placeholder defaults.
- **Deliberate architecture deviation from the original plan**: the original Phase 6 design
  assumed a custom software glyph rasterizer (`StbTrueTypeSharp` + `GlyphCache` +
  `LinePlacer`/`CurvedLabelRenderer` compositing into a `PixelBuffer`) was required, reasoning
  that "no platform API anywhere draws per-glyph text along an arbitrary path" - true for a
  single API call laying out a whole string on a curve, but the actual implementation instead
  places one real native `TextBlock` PER CHARACTER, each with its own `RotateTransform`
  matching the path's local tangent angle, staying entirely on native WPF APIs. This avoids
  taking on a new external font-rasterization dependency and a real software rasterizer for a
  single-turn implementation - a genuine, deliberate simplification, not an oversight. Revisit
  if per-glyph `TextBlock` count doesn't scale to the phone's real label density.
- **The same rotation-flip mechanism promised for the "text needs to stay readable under
  rotation" question is implemented and works**: the curved engine projects its polyline into
  current-rotation screen space (same `RotateMapToScreen` used for point labels), then reverses
  the walk direction if the overall chord points into the screen's "upside-down" half (its X
  component negative) - so a road name always reads left-to-right on screen regardless of
  heading, confirmed by the same real-screenshot methodology already established for Phase 4b's
  rotation work.
- **Real bug found and fixed: a genuine UI hang**, not a cosmetic issue. Root cause: character-
  width measurement for arc-length walking originally created a full `TextBlock` + ran WPF
  layout `Measure()` **per character**, called from `RefreshLabels` - which itself reruns after
  every single tile load (not just the newly-loaded one) over the whole active-tile label set.
  With many curved labels streaming in during initial pan/load, this compounded into a real,
  measured UI-thread hang (window title showed "(Not responding)", confirmed via
  `Process.Responding == False` before the fix). **Fixed with `FormattedText`** (WPF's
  lightweight, non-visual-tree text-measurement API) instead of a throwaway `TextBlock` per
  character, plus a `(face,size,char) -> width` memoization cache (`_charWidthCache`) so even
  `FormattedText` construction only happens once per distinct glyph rather than once per
  occurrence. **Verified fixed**, not just patched blindly: `Process.Responding` confirmed
  `True` after the fix, with the same real data that hung before it.
- **Known, real, undealt-with limitation** (not yet a bug worth fixing on its own, matches the
  "no dedup/collision yet" scope): a road/trail spanning more than one `.br4` data tile within
  a single display tile's `ComputeCoverSet` gets a separate `LabelCandidate` per data-tile
  line-segment, each independently arc-placed from its own start - visibly overlapping/
  duplicate label instances near a data-tile seam are possible and were seen in the real
  screenshot. `repeat-distance` dedup and the shared `CollisionIndex` (Phase 6d) are what
  actually fixes this, same as the "too many house numbers" nitpick above - both are the same
  underlying missing piece, not two separate problems.

**What's still not built, honestly (as of Phase 6b/6c)**: shields, `<format>` rich-text runs,
`orientation="angle"` data-driven rotation, element pooling (curved-engine and upright-engine
both still rebuild-from-scratch on every `RefreshLabels` call), and - the big remaining piece -
the shared `CollisionIndex` (Phase 6d), which is what actually fixes both remaining
user-reported nitpicks (too many house numbers, overlapping road-name instances near tile
seams) rather than a cosmetic tweak to either engine.

### Phase 6c continued — real performance investigation: two genuine freezes found and fixed,
### two more real perf problems found and only partially fixed, current status IN PROGRESS

Real user reports, in order, each one real and each one requiring actual measurement (not
guessing) to root-cause:

**Bug 1 - a real freeze on first launch, before any tile even painted.** Root cause:
`RefreshLabels` (the label rebuild) ran synchronously and reran the WHOLE label set on every
single tile load, not just the newly-arrived one - with the curved engine's real per-
character work, this is O(tiles²) worth of increasingly expensive synchronous UI-thread work
as tiles stream in. `Process.Responding` polling (PowerShell-driven) did NOT reliably catch
this - it reads `True` in short gaps between bursts of work while the app is still
effectively unusable overall; this was a real methodology dead-end, abandoned in favor of
instrumentation built into the app itself (below). **Fixed**: `RefreshLabels` is now a
debounce wrapper (150ms `DispatcherTimer`, `Stop()`+`Start()` on every call) around the real
work, now called `RefreshLabelsCore` - a burst of tile loads collapses into one real rebuild
after the burst quiets down, not one rebuild per tile. This was already the plan's own
documented intention ("Performance" section above: "debounced, not per-frame") - it just
wasn't actually built that way in the first Phase 6c pass.

**Bug 2 - a second real freeze, this time from continuous panning** (every `MouseMove` during
a drag calls `UpdateTiles` → `RefreshLabels`; before debouncing, EVERY mouse-move event
during a drag triggered a full expensive rebuild). **Fixed by the same debounce** - during an
active drag, `RefreshLabels` keeps resetting the timer without ever firing, so no rebuild
work happens until the drag settles.

**Real defensive guards added while investigating (not confirmed as the actual root cause of
either freeze, but genuine risk found by code inspection and worth keeping regardless):**
`DrawCurvedLabel`'s repeat-placement loop (`for (startArc ...; startArc += step)`) could loop
effectively forever if `totalLength` ever became `Infinity` (a degenerate/NaN-propagating
polyline from a bad transform edge case) - `startArc += step` would eventually stop advancing
at all once `startArc` vastly exceeds `step` (double-precision saturation). Fixed with an
`IsFinitePositive` guard on `totalLength`/`textLength`/`step`, PLUS an independent hard cap
(`maxInstancesPerLine`, now 5) so the loop is bounded by iteration count no matter what the
float math does.

**Instrumentation added, directly per user request ("add actual debug logging and perf
metrics to the program itself, instead of screwing around with PowerShell")** - this replaced
an explicitly-abandoned approach (PowerShell `Process.Responding` polling and screenshot
automation both proved unreliable/misleading for characterizing this). `RefreshLabelsCore`
now times itself with `Stopwatch` (broken into point-label time, curved-label time, bitmap-
render time), counts candidates/glyphs/actual-draw-calls, and logs every rebuild to
`perf.log` next to the exe (`LogPerf`) plus two live status-bar lines (`UpdateTimeText`,
`PerfText`) - this is a durable, reusable diagnostic, not a one-off debugging hack; keep it
for any future perf work in this viewer.

**Bug 3, found via the instrumentation, NOT by guessing: `TextBlock`/`FrameworkElement` was
fundamentally too heavy to create at this volume.** Real measured numbers, one rebuild over a
real dense area: **44,933 individual `TextBlock` elements, 3.4 seconds**, one `TextBlock` per
glyph plus up to 8 more per glyph for halo copies, all added to `_pinCanvas.Children`. This
also explained "even after it renders, panning isn't smooth" - WPF's layout/hit-testing
system has to walk every element in the visual tree on every subsequent interaction, not just
during the rebuild. **Fixed** (a real architecture change, not a tuning tweak): replaced ALL
per-glyph `TextBlock` creation, in both engines, with direct `DrawingContext.DrawText` calls
into ONE `DrawingVisual`, composited once per rebuild into a single `RenderTargetBitmap`
shown by one `Image` (`_labelOverlayImage`, created once in the constructor, never recreated -
`_pinCanvas` now holds exactly one child, not thousands). This is the standard WPF technique
for large text/graphics volumes. `DrawPointLabel`/`DrawCurvedLabel`/`PlaceCurvedInstance`/
`DrawCurvedChar` all now take a `DrawingContext dc` parameter instead of building/positioning
`TextBlock`s.

**Bug 4, found via the SAME instrumentation immediately after fixing Bug 3 - the DrawingVisual
fix alone was NOT enough, real numbers proved it, don't assume a fix worked without
re-measuring:** rebuild time barely moved (4822ms, then 4757ms after also caching `Typeface`
by face name - `Typeface` construction against a real file-backed custom `FontFamily` does
real font-resolution work per call, a known WPF cost, but caching it turned out not to be the
dominant factor here). Added a `_drawTextCallCount` counter to get precise data instead of
guessing again: **50,722 actual `DrawText` calls for only 6,223 distinct glyph placements -
an ~8x multiplier**, exactly matching the 8-offset-copy halo technique applied per-glyph on
curved text (most real line-symbolizers have `halo-fill` set). Also measured
`RenderTargetBitmap.Render()` itself: **1,070ms of the 4,838ms total** - compositing a
`DrawingVisual` with 50k+ primitives into a bitmap has real, separate cost from constructing
those primitives in the first place, not something the per-call `DrawText` optimization
touches at all.

**Current status: genuinely IN PROGRESS, not resolved.** Both freezes (Bugs 1 and 2) are
confirmed fixed - the app no longer becomes fully unresponsive on launch or while dragging.
But a full label rebuild still takes multiple seconds (measured 4.8s on a real dense area),
and the debounce that fixed the freezes introduced a new real UX problem, reported
immediately after: **during an active pan, the label overlay doesn't move at all - it stays
at its pre-drag screen position for the whole gesture, then jumps to the correct position
1-2 seconds after mouse-up** (the debounced rebuild finally completing). This is a real,
predictable consequence of debouncing that wasn't accounted for: deferring the RENDER doesn't
have to mean deferring the POSITION too. The original Phase 6 "Performance" section already
named the correct fix and it was never implemented: *"during active gestures just translate
the existing overlay bitmap"* - i.e. during a drag, cheaply reposition the already-rendered
`_labelOverlayImage` by the pan delta (`Canvas.SetLeft`/`SetTop`, or a `TranslateTransform`)
so it visually tracks the map underneath it approximately, without regenerating its content,
and only run the real `RefreshLabelsCore` rebuild once the drag settles (already what the
debounce does) - this is genuinely still to be implemented, not done.

**Update - both done, verified with real numbers and a real screenshot, not assumed:**

1. **Translate-during-drag - DONE.** `MainWindow` now tracks what view state
   (`_labelOverlayCenterX/Y`, `_labelOverlayRotationDegrees`, `_labelOverlayZoom`)
   `_labelOverlayImage`'s current CONTENT was actually rendered for, set right after every
   real `RefreshLabelsCore` completes. A new `RepositionLabelOverlayForPan` (called from
   `UpdateTiles`, so on every pan/zoom/rotate tick including every `MouseMove` during a drag)
   cheaply translates the existing overlay by the map-pixel delta between the current view and
   that recorded state - `Canvas.SetLeft`/`SetTop`, rotated into screen space via the same
   `RotateMapToScreen` helper already used for label positions. **Deliberately a no-op when
   zoom or rotation differ** from what the overlay was rendered for - a pure translation is
   only a correct representation of a plain center (pan) change: rotation moves every label
   along its own arc around the viewport center, which one shared translate can't represent,
   and even if it geometrically could, translating wouldn't re-orient the glyphs to stay
   upright. Left frozen in that case (same as before this fix) - acceptable since rotation
   here is only ever a discrete, infrequent button click, not a continuous drag, so the ~150ms
   debounce lag there is a much smaller problem than the continuous-pan case was.
   **Verified with a real before/mid-drag screenshot pair** (a real simulated OS-level mouse
   drag, not a mock): labels visibly moved together with their map features mid-gesture (the
   "Dohnálkův park" label still sitting on the park polygon, "Radegast Slezsko" still
   following its route, road names still on their roads) - not frozen at the pre-drag
   position, confirming the translate is geometrically correct, not just present.

2. **Halo draw-call volume - partially done.** Reduced `HaloOffsetCount` from 8 to 4 (cardinal
   directions only, N/E/S/W) in both engines - a real, deliberate fidelity-vs-cost tradeoff
   (a slightly coarser halo, most visible on diagonal glyph edges), not just a knob turned for
   its own sake: the WP8.1/Lumia target is real hardware, much weaker than the desktop dev
   machine this was measured on, so cost reduction here matters beyond just this viewer's own
   smoothness. **Measured, not assumed**: one real rebuild over the same dense area went from
   4,838ms → 2,775ms total (~43% faster), `drawTextCalls` 50,722 → 28,830 (~43% fewer, roughly
   matching the expected ~(1+4)/(1+8) ratio for halo'd labels), `bitmapRender` 1,070ms → 558ms
   (confirms the bitmap-composite cost scales with primitive count, not a fixed per-call
   `RenderTargetBitmap` overhead). **Still ~2.8 seconds for one real dense-area rebuild** -
   real, meaningful progress, not a full fix; the remaining items below are still open.

**A per-tile label rendering/caching architecture was explicitly considered and rejected for
now** (raised directly: "wouldn't it be better to do it in tiles... combined with translation
when panning"). Real pros weighed: panning cost would then match "how much is new" rather
than "how much is visible" (matching the existing `_renderCache` pattern for pixel tiles),
and rotation-triggered full-invalidation is a correct, if expensive, fallback. Real cons that
tipped the decision: (1) it's in genuine structural tension with the still-unbuilt
`CollisionIndex` (Phase 6d) - true cross-tile-boundary collision needs placement decisions
made globally before any per-tile caching happens, which is a meaningfully harder design than
either piece alone (real tiled-vector renderers like Mapbox GL/MapLibre solve this by keeping
placement global/vector-based and only caching the FINAL rasterized glyphs per tile, not by
naively rendering-and-caching each tile's labels independently); (2) rotation invalidates the
whole label-tile cache anyway (self-acknowledged in the proposal) - curved labels' reading-
direction flip depends on current heading, so a cached tile's glyph-by-glyph layout can be
entirely wrong post-rotation, not just mis-oriented, so the caching payoff is panning-only;
(3) curved labels routinely straddle tile boundaries in screen space, needing the same kind
of margin/bleed handling `TileRenderer.Margin` already solves for vector geometry - solvable,
but real added complexity; (4) it doesn't actually fix the measured cost problem (the 8x halo
multiplier, the `RenderTargetBitmap.Render()` cost), just changes how often it's paid - those
still need their own fix regardless of tiling. **Decision**: keep the single-viewport-image
architecture; solved the "labels lag during pan" complaint (the actual practical motivation
for considering tiling) via translate-during-drag instead, which gets most of the real-world
benefit without the collision-system entanglement. Revisit real per-tile label caching only
after Phase 6d's `CollisionIndex` exists and its design is known, since the two would need to
be co-designed, not bolted together after the fact.

**Remaining real work, honestly listed, not yet done:**
1. **Reduce draw-call volume further** - halo is down to 4 copies (from 8) but still the
   largest cost driver by far. A fundamentally cheaper halo technique (e.g. a
   `DrawGeometry`-based outline instead of N offset copies) is still worth investigating if
   2.8s/rebuild isn't good enough once more real-world testing happens.
2. **`RenderTargetBitmap.Render()`'s own cost** (558ms after the halo reduction, was 1,070ms)
   is still unexplained/unaddressed beyond "it scales with primitive count" - worth
   understanding whether a smaller/dirty-region-only render, a different bitmap format, or
   avoiding a full-viewport-sized re-render every time helps further.
3. **Phase 6d's `CollisionIndex`** would also directly reduce total candidate/glyph count
   (fewer labels surviving to be drawn at all) - already known to fix the "too many house
   numbers"/tile-seam-overlap nitpicks, but it's now ALSO a real performance lever, not just
   a visual-correctness one.
4. Re-measure after each of the above - this investigation's own lesson, more than once now:
   a plausible-sounding fix (DrawingVisual instead of TextBlock; Typeface caching) can measure
   as barely-helping-at-all in practice, while a "just turn a number down" change (halo copy
   count) can measure as a genuine, substantial win. Trust `perf.log`, not intuition, for
   every future change here.

---

## Phase 7 — POI pins — **DONE on desktop. See "HANDOFF" at the end of this file before starting the phone app.**

> The four Phase 7 sections below were written in order across 2026-08-28 and the earlier ones are
> partly superseded by the later ones. Read them newest-first: **HANDOFF** (end of file) → **Phase
> 7b** (tap) → **Stage C … BUILT** → the original plan. In particular the original plan assumes the
> `.br4` POI tiles are the source; they are not, `/poiagg lookupbox` is.


Upright POI icons (restaurant/shop/bus-stop/etc.) from the separate `poi_multiset.xml`
mapset — its own type namespace, its own `.br4` tiles under `poi/online/v7/`, its own
symbolizer catalog (not `map_tourist.xml`'s). That mapset's own symbolizer catalog is a
separate piece of work, but its labels are Point-geometry by nature, so it reuses Phase 6's
upright engine (`IUprightLabelHost`, `CollisionIndex`) unchanged — `LabelEngine`'s classify
step should not assume it only ever sees `map_tourist.xml` symbolizers. Gets its own on/off
toggle in `MapRender.TestApp` once built, alongside the Phase 4 hillshade toggle and Phase 6
label toggle — by this point the viewer is a real feature-complete visual QA tool for the
whole renderer, not just tile geometry.

## Verification

- **Phase 0:** `Br4Decoder.exe debug <tile> <zoom>` on `16-36060-22253.br4` — all 21 blocks
  decode, no "not implemented", street names appear under typeId 4665. Then the full-corpus
  run over `testbr4files/` + `hajveslezsku/` with zero block-level failures.
- **Phase 2:** unit-style checks in the WPF test app — fill a known polygon and assert
  coverage at edge pixels; stroke a straight line and assert width; dash a line and count runs.
- **Phase 3a/3b (actual, superseded the pre-execution plan below):** done via
  `Br4Decoder.exe rendertile`/`spritetest` against real corpus data — see the Phase 3/3b
  "Actual outcome" write-ups above, not the reference-image comparison originally sketched
  here (there still is no captured mapy.cz reference render in the repo — still worth doing
  once Phase 3c exists, see the next bullet).
- **Phase 3c:** see that section's own Verification paragraph above.
- **Phase 3+ (original pre-execution idea, not yet done):** render a tile beside a captured
  reference. Capture one first — either a screenshot of the same tile from mapy.cz in a
  browser at the matching z/x/y, or the raster endpoint the app already uses
  (`api.mapy.com/v1/maptiles/outdoor/256/{z}/{x}/{y}`, a near-but-not-identical style). A
  batch mode rendering a directory of tiles and reporting mean absolute error per tile would
  make changes measurable rather than eyeballed — natural fit for `MapRender.TestApp` once it
  exists.
- **Phase 4:** covered above via `Br4Decoder.exe rendercheck` (raster background layers) -
  done.
- **Phase 4b (hillshade, GPU-only, no CPU reference to diff against by design):** GPU
  bring-up done via `Br4Decoder.exe hillshadetest` — the terrain tile with known local
  relief (`13-4540-2813`, 833–1280 m) through the real shader, default vs. 180°-flipped sun,
  numerically diffed (not eyeballed) - 64,737/65,536 pixels changed, confirming real
  direction-dependent shading. Still to verify once viewer-integrated: ridges/valleys read
  correctly by eye against real terrain at a real, geographically-aligned tile; the
  screen-relative light mode's ~200ms-throttled reshade doesn't visibly stall the tile-grid
  rotation running at full rate alongside it.
- **Phase 5:** build the WP8.1 project — it is the real test that the shared project stays
  C#6-clean and platform-free. Time one tile render on-device; if it exceeds ~250 ms, profile
  the rasterizer before adding sprites.
- **Phase 6:** confirm `StbTrueTypeSharp` actually loads and shapes Czech diacritics first —
  load `Liberation%20Sans%20Narrow%20Bold.ttf` and assert glyph lookup succeeds for `č`
  (U+010D) and `ř` (U+0159) with a sane advance width; a missing-glyph box is the likeliest
  first bug. Verify the FNV-1 lookup by asserting typeId 8617 resolves `[text2]` to
  "skatepark" and typeId 3582 resolves `[addr]` to a house number, matching values already
  dumped by `Br4Decoder.exe debug`. Confirm the WP8.1 bundled-font mechanism works before
  building on it further — a `TextBlock` with `FontFamily="/HikeMapy;component/Fonts/
  Liberation%20Sans%20Narrow%20Bold.ttf#Liberation Sans Narrow Bold"` must actually render on
  a real device/emulator, not just compile. Then render a fixed label set at 0° and 45°
  viewport rotation: upright labels (native `TextBlock`) must stay upright and unrotated, and
  curved labels (rasterizer) must follow their line and rotate with the map. Finally, place a
  city name and a road name close enough in the source data that they'd overlap on screen,
  and confirm the shared `CollisionIndex` drops one even though they're drawn by two
  different engines.
- **Phase 7:** render a real `poi/online/v7` tile's POI pins in `MapRender.TestApp`
  alongside `map_tourist.xml`-driven content and confirm no crashes/collisions from assuming
  a single symbolizer catalog anywhere in the shared `LabelEngine`/`CollisionIndex` code.

---

## Stage C (Phase 7) — POI icons: BUILT, and the source changed mid-way (2026-08-28)

**The POI source is `/poiagg` `lookupbox`, NOT the `poi/online/v7` `.br4` tiles.** The plan below
assumed the tiles. They decode correctly and that work is kept (`PoiTileReader`, exercised by
`Br4Decoder.exe poitest`), but this repo only captured grids 11, 14, 15, 17, 18 — so at any other
display zoom the viewer had to substitute a neighbouring grid and showed the wrong POI density
(4 icons where mapy.cz shows 10, at z17). `lookupbox` answers for an arbitrary bbox at an
arbitrary zoom, so there is no gap and no substitution. `ParserTest` already had the client.

Shared code now: `MapRender.Shared/Frpc/*`, `Poi/PoiAggProtocol.cs` (request build + response
parse, no HTTP), `Poi/PoiIconCatalog.cs`, `Poi/BoundingBox|PoiMarker|PoiLookupResult|PoiLookupOptions`.
Platform code stays in the viewer: `PoiAggSource` (HTTP + disk cache + lat/lon→global pixels) and
`PoiIconStore` (catalog + icon PNG fetch, disk cache under `%TEMP%\HikeMapy\poi`).

**Three measured values that are easy to get wrong and invisible when wrong:**

1. **`PoiLookupOptions.ZoomCorrection = 0`, not poi.js's `-2`.** poi.js's "zoom" is not this
   renderer's display zoom. Swept against the live server for one fixed bbox
   (`Br4Decoder.exe poiagg 18.0940104 49.8979794 17 1520 716`): corrections −3/−2/−1/0/+1 give
   2/11/13/**34**/41 markers inside the bbox. Only 0 returns the POIs mapy.cz actually draws on
   that view. A wrong value is not an error — the layer is just uniformly too sparse.
2. **Icon size 20×20 px, `keepSize="true"`** (`poi_multiset.xml` pointsymbolizer), art fetched at
   `?scale=2` (40×40 confirmed). **No collision margin** — that symbolizer has no `margin`
   attribute, unlike a textsymbolizer.
3. **TEXT AND POI ICONS DO NOT COLLIDE.** Each kind only suppresses its own
   (`CollideTextOnly` / `CollidePoiOnly`). Confirmed visually against mapy.cz: the skatepark icon
   is drawn straight through the middle of the word "skatepark", and "Dohnálkův park" prints under
   its own park icons. An earlier version here widened text's mask to include the icon layer, and
   the result was exactly those two labels disappearing. **Icons paint ON TOP of text**, and that
   z-order is a deferred second draw pass (`acceptedPoi`), NOT the arbitration sort — that sort's
   first key is incumbency, which interleaves the two kinds differently frame to frame, so using
   it for depth would make icons flip in front of and behind labels while panning.

**The bug worth remembering:** almost no icons drew, and it was neither collision crowding nor
the marker obstacles nor duplicate POIs (all three were wrong guesses; the "duplicates" turned
out to be `poitest` reading the same tile out of two HAR captures). It was **incumbency**: the
label sort keys on `WasAccepted` *before* the priority band, so on the pass where icons first
appear, every previously-accepted text label sorts ahead of them and the icons arbitrate last
against a full screen. `ForcePoiRearbitration` clears `_prevAcceptedIds`, not just
`_hasPrevAccepted`. 6/18 drawn → 18/18.

**Verification hooks added:** `MapRender.TestApp.exe --poi --dump-labels <path.png>` writes the
overlay bitmap after every rebuild (the perf log counts `DrawImage` calls, which is *not*
evidence anything is visible — that mistake cost a full round trip). The perf line carries both
subsystems' state, so "no icons" can be told apart from catalog-not-loaded, nothing-matched,
still-downloading, permanently-failed, and drawn-but-invisible.

### Co-located POIs are SPREAD, never dropped — `CHelixPositions` (func6471)

mapy.cz does not suppress POIs that share a position: a library and an information centre, or a
pub and a hotel, carry identical coordinates and **both** are drawn, the second shifted sideways.
Measured on the default z17 view — 2 pairs at exactly **0.0px** (`Knihovna a infocentrum` twice;
`Hotel Pod Hůrkou`/`Pivnice Pod Hůrkou`) plus 5 pairs within 20px.

The engine has a dedicated mechanism. `CSameMarkPoiGroup` collects POIs sharing a mark,
`GetPoiOrder` (func6454) gives each a stable index keyed on its **poiId**, and
`CPointPoiRenderObject::SetSameMarkPoiGroup` (func6492) offsets the mark by
`pixelSize * step * spiral[order]`, clamping `order` to the last table entry.

`CHelixPositions` is constructed once as `(10 rings, 20.0f, 10 rings, 10.0f)` and builds **two**
tables of `(2*10-1)^2 = 361` slots, each a **square spiral** of integer grid cells, stable-sorted
nearest-first. Decoded generator (`SameMarkSpiral.Generate`): for index `i>0`, ring `r` is the
smallest with `(2r+1)^2 > i`; `o = i - (2r-1)^2`; `side = o / 2r`; `p = o mod 2r`; then

| side | x | y |
|---|---|---|
| 0 | `r` | `p - r + 1` |
| 1 | `r - p - 1` | `r` |
| 2 | `-r` | `p` → `r - p - 1` |
| 3 | `p - r + 1` | `-r` |

After the nearest-first sort, slot 1 is `(1,0)` — directly right — then the other axis neighbours,
then diagonals. **The two tables do different jobs and both are needed:**

- **spiral 1 (`20.0f`) — same-mark layout.** Only fires on *identical* positions. Adding it alone
  barely moved the drawn count, because only 2 pairs in view are truly co-located.
- **spiral 2 (`10.0f`) — collision search.** For pins merely *near* each other (8.9px, 9.9px,
  17.2px in the measured view). Walks nearest-first slots until the scene accepts one. This is
  what took 36/43 drawn → 45/45.

**NOT reproduced:** the real search also has a **directional preference** — a dot product against
a per-POI unit vector must exceed `0.77`, from a third normalized table at data address 527548.
The source of that per-POI direction was not traced. Consequence: which *side* a contested pin
moves to may differ from mapy.cz; how far it moves should not.

**Calibrated, not derived:** `PoiSameMarkStepPx = 10` and `PoiCollisionSizePx = 10` (both
`PoiIconSizePx/2`). The `20.0f` → screen-pixels path runs through a virtual dispatch that was
never traced, so the constructor argument was never established as "20 screen pixels". At a 20px
collision box, a slot one icon width away leaves two boxes exactly edge-to-edge, which SAT counts
as touching — the same-mark slot was rejected and the pin fell through to the search, landing a
further step out. Shrinking the *collision* footprint (not the drawn size) to 10px fixed the
compounding and took nudges to zero. The drawn art really is smaller than its box: 40×40 at
`?scale=2` for a nominal 20×20, with transparent padding.

### POI fetching: tile-aligned overscan

`PoiAggSource` queries a box covering the viewport's **tile range grown by `OverscanTiles = 2`
on every side**, and refetches only when the viewport leaves the covered box.

The tile snapping is the load-bearing part. An earlier version padded by a fraction of the
viewport around the live centre — that avoided a fetch per pan, but every box it fetched was
unique to the centre it was fetched at, so nothing was reusable: pan away and back and it fetched
twice. Now two views a few pixels apart produce the identical tile range, the identical cache key
(integers: `z17_72119_44505_72131_44515.frpc`), and no request at all.

Measured: 6 small pans (~360px) → **1** network fetch. Pan ~3000px away and back → **2** network
fetches total, the return trip served entirely from disk (`net=2 disk=3`). The status line carries
`net=`/`disk=` precisely so this stays checkable.

---

## Phase 7b — POI tap: desktop click (BUILT) and the phone disambiguation list (PLAN)

### What exists now, in `MapRender.TestApp`

Click a POI icon and a popup gives its name, lat/lon, typeId and id. Three pieces:

- **`MapRender.Shared/Poi/PoiHitTester.cs`** — takes screen-space targets plus a tap point and a
  `slop` radius, returns **every** hit, nearest centre first. Shared on purpose; the phone reuses
  it unchanged.
- **`_poiHitTargets`** in the viewer — rebuilt whenever labels are, from **every POI candidate,
  drawn or suppressed**. A drawn icon is anchored where it was *painted* (so a nudged icon is
  clickable where the user sees it); a suppressed one at the position it would have had.
  Suppressed POIs must be hit-testable: in a tight cluster the icon the collision pass dropped is
  frequently the one being aimed at, and a POI that cannot be reached because something was
  painted over it is simply lost.
- Stored in **collision space**, not screen pixels, with the screen offset recomputed at click
  time (`CurrentCollisionToScreen`). A pan that only translates the cached overlay without a
  rebuild would otherwise leave the hit boxes behind where the icons used to be.

`PoiClickSlopPx = PoiIconSizePx/2` (10px) even for a mouse, so a 20px icon answers to a 40px
square. Zero was wrong: cluster members sit ~10px apart, so reaching a suppressed one meant
pixel-exact aim at a spot with nothing drawn on it.

The popup lists *all* hits — icon left, name + coords right, thin separator between rows —
even though a mouse could reasonably take the top one. That keeps the multi-hit path exercised on
every desktop run instead of first appearing on the phone. Suppressed entries are dimmed to 45%
and tagged `(hidden)`; showing on-map and off-map POIs identically would be misleading.

Every click logs `poi click at (x,y): N hit(s) of M target(s), slop S` — "nothing happened when I
clicked" and "the hit test found nothing there" are otherwise indistinguishable, an ambiguity that
cost real time twice in this session.

### Phase 7b plan — tapping on WP8.1

**The problem is real and specific.** Icons are 20px and get nudged to ~10px separation, so two
neighbouring POIs occupy roughly one fingertip. Measured on the default view: 2 pairs at exactly
0.0px apart before nudging (`Knihovna a infocentrum`, `Hotel Pod Hůrkou`/`Pivnice Pod Hůrkou`) and
5 pairs within 20px. A single-result hit test would make one of each pair unreachable.

1. **Slop, not precision.** `PoiClickSlopPx` is `PoiIconSizePx / 2` = 10px on desktop (it was 0
   originally; a zero-slop mouse target made the chooser almost impossible to trigger, so the
   multi-hit path never got exercised). On the phone set it from the real
   touch target guidance (~9mm ⇒ roughly 34px at WVGA, 51px at 720p) — computed from
   `DisplayProperties.LogicalDpi`, not hardcoded. This is the one number that decides how often
   the list appears.

2. **Always go through the list.** Do NOT special-case one hit. `HitTest` returns a sorted list;
   the UI shows a chooser when `Count > 1` and goes straight to detail when `Count == 1`. Same
   code path, so the rare case can't rot.

3. **The chooser.** A bottom sheet (`Popup` + `ListBox`) rather than a `MessageDialog`: it needs a
   row per POI with its icon, name and category, and it must be dismissable by tapping the map.
   Order is the hit test's — nearest centre first — which is what the user aimed at.

4. **Detail view.** Name, coordinates, category. `PoiPlacement` already carries `Title`, `Lat`,
   `Lon`, `TypeId`, `Id`. Anything richer (opening hours, phone, photos) is a separate `/poiagg`
   detail call, out of scope here — the `Id` is the key for it when it is wanted.

5. **What must NOT be reused from the desktop host.** `PoiHitTarget` is screen-space, so the
   caller has to apply the phone's own view transform. Do not port `CurrentCollisionToScreen`
   verbatim — the phone rotates the whole tile grid rather than keeping an unrotated overlay
   (see the rotation section), so its collision→screen mapping differs.

6. **Verification.** Tap each of the two known co-located pairs above and confirm both members are
   reachable; tap 30px off an icon and confirm nothing opens. Both are checkable in the desktop
   viewer first by raising `PoiClickSlopPx`.

---

## HANDOFF — state at the end of 2026-08-28, before starting the phone app

### Where the POI code lives

**`MapRender.Shared/` (portable, compiles into WP8.1 — use all of this):**

| File | What |
|---|---|
| `Frpc/FrpcReader\|Writer\|Exception.cs` | Seznam's binary FRPC codec. Moved out of `ParserTest`. |
| `Poi/PoiAggProtocol.cs` | `BuildLookupBox` / `ParseLookupResponse` / `ToGlobalPixels` / `FromGlobalPixels`. **No HTTP** — the host brings its own. |
| `Poi/PoiIconCatalog.cs` | `poiicons` request + parse; `typeId → icon_id → URL`. |
| `Poi/PoiPlacement.cs` | One POI ready to place (global px, lat/lon, typeId, id, title). |
| `Poi/SameMarkSpiral.cs` | `CHelixPositions` port — the co-location spread. |
| `Poi/PoiHitTester.cs` | Tap → all hits, nearest first. |
| `Poi/BoundingBox\|PoiMarker\|PoiLookupResult\|PoiLookupOptions.cs` | Request/response models. |
| `Poi/PoiTileReader.cs` | `.br4` POI tile decode. **Not used by the renderer** — kept because the format work is real and `Br4Decoder.exe poitest` exercises it. |

**`MapRender.TestApp/` (desktop-only — reimplement, don't port):**
`PoiAggSource.cs` (HttpClient + disk cache + tile-aligned overscan), `PoiIconStore.cs`
(catalog/icon fetch + `%TEMP%\HikeMapy\poi` cache), and the POI parts of `MainWindow.xaml.cs`.

### Invariants a second host must not break

1. **Background work must never throw out of `Task.Run`.** An escaping exception becomes an
   unobserved task exception, silently discarded, and leaves `_catalogRequested`/`_fetching` stuck
   — a permanently dead layer with no message anywhere. Every such body is wrapped and resets its
   own state on failure. Only catching `IOException` on cache reads was the original form of this
   bug.
2. **A newly appearing candidate must not be arbitrated against a screen full of incumbents.**
   The label sort keys on `WasAccepted` *before* priority. Whenever the POI candidate set changes
   (layer toggled, icon finished downloading), clear `_prevAcceptedIds` — not just
   `_hasPrevAccepted`. This is `ForcePoiRearbitration`.
3. **Z-order must not ride on the arbitration sort** (see the layer notes above).
4. **Hit targets in map space, not screen space**, converted at tap time.

### Tools

- `Br4Decoder.exe poiagg <lon> <lat> <zoom> [w] [h]` — live lookupbox, sweeps `ZoomCorrection`,
  reports co-location distances. This is how `ZoomCorrection = 0` was established.
- `Br4Decoder.exe poitest <displayZoom> [online]` — `.br4` POI tiles + live catalog check.
- `MapRender.TestApp.exe --poi | --poi-all | --dump-labels <path.png>` — POI on / POI with
  collisions ignored / dump the overlay bitmap every rebuild.
- `tools/pantest.ps1` — label pan-stability regression.

### Known-not-done

- **Directional preference in the nudge search** (the `0.77` dot product, third table at 527548) —
  which side a contested pin moves to may differ from mapy.cz.
- **Branded per-POI images.** Attribute `1827778371` carries a `size;url` list at 20/40/80px
  (Kaufland, TQM). Precedence vs. the category icon undecided. `/poiagg` markers also carry an
  `icon` struct that has not been examined.
- **200 ms label cross-fade** (`CAnchor::UpdateFadeAnimation`, func5516) — still unported; labels
  pop when tiles genuinely arrive.
- **`AnchorZoomOffset = 2`** in the label engine remains the one empirical constant, never
  validated side-by-side against real mapy.cz.
- POI **line/polygon** types (3–7, 10–13 in `poi_multiset.xml`) are ignored; point types 1/2/8/9
  only. Type 2 ("paid — marker with shadow") is drawn as a plain icon; its `kapka.png` drop
  backdrop is not implemented.

---

## Stage C (Phase 7) — POI icons: agreed implementation order (2026-08-28)

Unblocked as of 6d.6 item 9. Proposed order, smallest-risk first; nothing here needs new
collision or text machinery.

1. **Fix the POI string length prefix properly.** Not "trim two characters" - the prefix is
   codepoint `34` followed by the string's **UTF-8 byte length** (6d.6 item 10, verified against
   diacritic-bearing values where byte count differs from char count). Consume it as a length.
   The naive trim breaks at 256+ bytes.
2. **Lift the icon catalog into shared code.** `ParserTest/Poi/PoiIconCatalog` +
   `PoiAggClient`'s `poiicons` call currently live in the WPF test app. Move to
   `MapRender.Shared` (or a small `MapRender.Poi`), keeping `ParserTest` working. Cache the
   parsed catalog on disk - it is a startup-once, rarely-changing table.
3. **Icon asset fetch + cache.** `https://api.mapy.com/poiimg/icon/{icon_id}?scale=2` through
   the existing `ITileStore`/`IImageDecoder` abstractions so WP8.1 gets it for free. Icons are
   small and highly reused (one per typeId), so an in-memory dictionary plus an on-disk cache is
   enough.
4. **POI tile source.** `poi/online/v7/{set}/{z}-{x}-{y}.br4`. `FileTileStore` deliberately
   *prefers* `/wasm/tiles/` to avoid a real filename-collision bug (Phase 3c) - add an explicit
   POI lookup path rather than relaxing that preference, or the bug returns. POI `dataGrid` runs
   uncapped to 19; do not reuse `map_tourist`'s ≤16 cap.
5. **Render icons** in the existing screen-space overlay pass, as sprite blits, registered in
   `CollisionIndex` with their own `Layer` bit and `CanCollideWith` mask - no new collision code
   (this is the payoff for Stage A being written generically). Behind its own toggle, matching
   the Hillshade/Slope ones.
6. **Branded per-POI images.** Attribute `1827778371` carries a `size;url` list at 20/40/80 px
   (real examples: Kaufland, TQM). Decide precedence - observation so far suggests it overrides
   the category icon where present. Verify against real mapy.cz before assuming.

**Verification standard for this stage** (unchanged from the rest of the project): a real
side-by-side against mapy.cz plus a `perf.log` re-measure, and `tools/pantest.ps1` to confirm
adding icons to the collision index did not reintroduce label flicker.
