# Phone user-selectable tile render scale (1.0x / 1.5x / 2.0x)

Status: **PLAN ONLY - written 2026-09-02, not started.** User's explicit request, alongside
the rotation work: the phone's default tile size (256px, same physical pixels regardless of
device) is too small/soft on a 4.5" 1280x768 screen. Not a DPI-scale fix (blindly stretching
256px tiles to match device DPI would blur them) - instead, RE-RENDER each tile's vector
content at a bigger pixel budget, so text/roads/icons come out crisper AND physically bigger.
Three user-selectable levels: **1.0x** (256px tiles, today's default), **1.5x** (384px,
user's stated preference for the new default), **2.0x** (512px).

## Why this isn't a novel technique - prior art

This is exactly what MapLibre GL / Mapbox GL call `tileSize` (default 512, was 256 in older
versions) - render the SAME vector tile data into a bigger pixel buffer, and scale every
style-declared pixel dimension (stroke width, font size, icon size, halo) by the same ratio,
so proportions stay visually consistent while both crispness AND on-screen footprint increase.
Not experimental - a well-understood, widely-shipped map-rendering pattern.

## Why the user's "should be roughly the same performance" expectation is sound

A tile rendered at 1.5x scale costs ~1.5² = 2.25x more to rasterize (roughly proportional to
pixel count for fill/stroke work) - but at that same scale it also DISPLAYS at 1.5x the
screen footprint, so ~2.25x fewer tiles are needed to cover the same viewport. The two
roughly cancel: total pixels drawn across the visible screen area stays close to constant
regardless of scale. The one place this ISN'T exactly free: per-tile FIXED costs (BR4
decode/parse, one label-candidate pass per tile) don't shrink with scale, and there are FEWER
tiles at higher scale, so those fixed costs actually go DOWN slightly (a mild net win, not a
loss) - worth confirming on-device rather than assuming, per PHONE-LABEL-PERF-PLAN.md's own
lesson that "per-tile fixed cost x tile count" was a real, measured bottleneck before.

## Scope boundary - one real caveat, not fixable by this plan

Raster SPRITE assets (pattern-fill images, PolygonPatternSymbolizer/MarkersSymbolizer's
`ImgSrc`) are bitmap files at their own native resolution - scaling their DISPLAY size up
(via `pattern.Width`/`Height`) makes them occupy more pixels but does NOT add real detail to
them the way re-rasterizing vector content does; they'll look correspondingly softer at higher
tile scale unless higher-resolution source art is bundled separately. Not in scope here - flag
it, don't silently pretend it's solved. (Point-icon/POI rendering isn't built yet - Stage
4/7 - so this only affects the polygon pattern-fill path today.)

## Design

### 1. `TileRenderer.Render` gains a `scale` parameter (MapRender.Shared)

`OutputSize` (256) and `Margin` (48) stay the FIXED REFERENCE constants they are today -
nothing about tile ADDRESSING (z/x/y, dataGrid mapping) changes. A new `float scale` parameter
(default 1.0 via an overload, so every existing non-phone caller - Br4Decoder's
`rendertile`/`spritetest`, MapRender.TestApp - keeps working unchanged) drives:

- **Buffer size**: `bufSize = (int)(OutputSize * scale) + (int)(2 * Margin * scale)` instead
  of the current `OutputSize + 2*Margin`. `sink.Finish(...)` and every other place that reads
  `OutputSize`/`Margin` directly for buffer-sizing purposes needs the same substitution.
- **Geometry position mapping - free**: `TileTransform`'s constructor already takes
  `outputSize`/`margin` as PARAMETERS, not hardcoded constants (confirmed by reading
  `TileTransform.cs` directly) - passing `(int)(OutputSize*scale), Margin*scale` at its one
  call site (`Transform = new TileTransform(..., OutputSize, Margin)`) correctly scales every
  decoded feature's pixel position with zero further changes to the transform itself.
- **`ComputeCoverSet`**: same treatment - already takes `outputSize`/`margin` as parameters
  per its call site (`ComputeCoverSet(displayZ, displayX, displayY, dataZ, OutputSize,
  Margin)`) - pass the scaled values through.
- **Style-driven pixel values - NOT free, explicit `*scale` needed at each use site** (found by
  reading TileRenderer.cs directly, not guessed - this is the actual enumerated list, all
  within one 597-line file):
  - `sym.StrokeWidth` (line stroke width, `StrokePolyline` call)
  - `sym.DashArray` (needs a freshly-scaled COPY, not a scalar multiply - it's a `float[]`
    passed by reference into `StrokePolyline`; each dash length needs `*scale`)
  - `sym.OutlineWidth`, `sym.Radius` (circle/point symbolizer)
  - `sym.ShadowLength` (shadow offset magnitude)
  - Every pixel field copied onto a `LabelCandidate` in the two label-collection blocks
    (Point-kind and Line-kind text, ~340-425): `text.Size` (font size), `text.HaloRadius`,
    `text.WrapWidth`, `text.Margin`, `text.RepeatDistance`, `text.Dx.Evaluate(...)`,
    `text.Dy.Evaluate(...)` (both the Point anchor offset AND the Line PerpendicularOffset use
    of `Dy`). `text.MaxCharAngleDelta` (a DEGREES value, not a length) and `text.Spacing`
    (repeat-anchor step - confirm whether this is a pixel length needing scale or a unitless
    ratio before changing it) are the two fields to double-check, not blindly scale.
  - **This is the key enabler for the phone side needing almost no separate change**: since
    `LabelCandidate`'s pixel fields already get scaled once, here, at the source, LabelModule
    (which just treats these as "the label's font size/margin/etc. in px") automatically
    renders at the right size with no changes to its own measurement/placement code.
  - `pattern.Width`/`pattern.Height` (polygon pattern-fill tiling size) - scale too, accepting
    the softness caveat above.
- **`Symbolizer` OBJECTS themselves are NOT mutated** - they're loaded once and shared/cached
  across every tile render at every zoom; scale is applied at each READ site, per render call,
  never written back.

### 2. `MapViewState` gains `TileRenderScale` (MapyCzWpClientRT) - same shape as `RotationDegrees`

`MapViewTransform.TileSize` STAYS `const 256` (still the correct base unit for tile
addressing) - a new mutable `_tileRenderScale` field (default **1.5**, per the user's stated
preference for the new default) is exposed via `MapViewState.TileRenderScale`, with a
`SetTileRenderScale(double scale)` method (clamped to {1.0, 1.5, 2.0} - reject/round anything
else) mirroring `RotateBy`/`ZoomBy`'s shape.

**Every current bare `TileSize` reference used for a position/grid/buffer computation becomes
`TileSize * view.TileRenderScale`** - found by grepping every phone-app `TileSize` occurrence
directly (not guessed): `MapViewTransform.PanByScreenDelta`/`RotateAndPanBy`'s `mapSize`
calc; `LabelModule`'s three `mapSize` calcs (RefreshLabels, RepositionOverlaysNow, PrepareOnUi);
`RendererModule`'s `private const int TileSize = MapViewTransform.TileSize` mirror (must
become a per-call computed value, not a const, once scale can change at runtime) and its ~15
downstream uses: every `mapSize` calc, the AABB tile-loop bounds (`startTileX`/`endTileX`/etc,
both the overscan and strict-visible rects), `DisplayTile`'s absolute tile position
(`x*TileSize`) AND its `WriteableBitmap`/`Image` sizing, and the WHOLE `BuildFallback`/
`CropAndUpscale` cross-zoom fallback path (currently hardcoded around fixed-size
`TileSize*TileSize` int arrays - needs the scaled value threaded through consistently, not
special-cased, since it's all internally-consistent index math against ONE shared size).

### 3. Render cache invalidation on a scale change

`_renderCache`/`_knownEmpty`/`_activeTiles` are keyed by plain `"z_x_y"` - a cached buffer from
before a scale change is the WRONG PIXEL SIZE for the new scale, not just stale content (unlike
a zoom change, where different zooms naturally use non-colliding cache keys already). Simplest
correct fix: on a `TileRenderScale` change, treat it exactly like `OnViewChangedCore`'s existing
zoom-change branch (clear `_activeTiles`/canvas children) but ALSO clear `_renderCache` and
`_knownEmpty` outright (a scale change is a rare, deliberate user action - full invalidation is
simpler and cheap enough, not worth a compound cache key for this).

### 4. GPU tile sink's fixed-size device buffer (`GetOrCreateGpuHost`)

Currently sized ONCE, at first use, from the UNSCALED constants (`TileRenderer.OutputSize + 2*
TileRenderer.Margin`) and reused for the rest of the app session (`_gpuHostInitAttempted`
gate). Two options: (a) recreate the D2D device/buffer on a scale change, mirroring the render-
cache invalidation above, or (b) size it ONCE for the LARGEST possible scale (2.0x) up front,
and have the CPU-side sink just use a sub-region at smaller scales. **(b) is simpler and avoids
a GPU-device-recreation code path that doesn't exist anywhere else in this app yet** - lean
that way unless device testing shows the extra headroom (2.0x buffer allocated even at 1.0x/
1.5x) costs something real.

### 5. UI control to pick the scale

A small tappable control cycling 1.0x -> 1.5x -> 2.0x -> 1.0x - matches the existing
"self-contained Chrome-band control" pattern (`CompassModule`/`SpinnerModule`): new
`Modules/TileScale/TileScaleModule.cs`, `Band => MapLayerBand.Chrome`, a small text button
("1.5x" etc.) positioned in a free Chrome corner (top-right is taken by zoom buttons,
bottom-left by debug rotate buttons, bottom-right by the compass - top-left now has the
spinner, but the spinner is only visible while loading, so sharing that corner, offset below/
beside it, is workable - confirm exact placement doesn't collide with the spinner once both are
on a real screen). Tap publishes a new `Core/Messages.cs` message
(`TileRenderScaleChangeRequested { double NewScale }`) subscribed by `MapView` (same
`IModuleContext.View`-is-read-only pattern `ResetRotationRequested` already established) which
calls `_transform.SetTileRenderScale(...)` + `NotifyViewChanged()`.

## Staged implementation

1. **`TileRenderer.Render` scale parameter + every enumerated style-pixel-value scaling site**
   (Design §1) - verified in isolation via `Br4Decoder.exe rendertile`/`MapRender.TestApp`
   (both already have manual, controlled ways to render one tile and LOOK at it) at scale
   1.0/1.5/2.0 BEFORE touching the phone app at all - confirms the rendering math is right
   with zero phone-side variables in the loop yet.
2. **`MapViewState.TileRenderScale` + the ~20 phone-app `TileSize` call sites** (Design §2) -
   wire a HARDCODED scale constant first (no UI yet), confirm the display grid/positioning math
   holds together at each of the three scales via the same debug-button-style approach rotation
   used (temporary, easy to drive without a UI control in the loop).
3. **Render cache invalidation** (Design §3) + **GPU host sizing decision** (Design §4).
4. **The real UI control** (Design §5), wired to the now-verified pipeline from steps 1-3.

## Open questions / flagged decisions for implementation time

- `text.Spacing`'s exact meaning (pixel length vs. unitless ratio) needs confirming from
  StyleReader/real style XML before deciding whether to scale it - flagged in Design §1,
  not pre-decided here.
- Exact screen position for the new scale-picker control - needs a look at the real device
  screen with the spinner/compass/debug buttons all present before finalizing (see Design §5).
- Whether `_gpuHostInitAttempted`'s current "once per app session" GPU device creation should
  become scale-aware immediately or deferred (Design §4's (a) vs (b) - leaning (b) initially).

## Verification plan

- Single-tile render (`Br4Decoder.exe rendertile`) at each scale, eyeballed side by side -
  text/strokes/halos should look proportionally IDENTICAL, just bigger/crisper, not distorted
  relative to each other (e.g. text growing but halo radius not following would look wrong).
- On-device: switch scale live, confirm the render cache actually invalidates (no stale-sized
  tiles bleeding through), confirm tile count on screen drops as scale increases (fewer,
  bigger tiles), confirm labels land in the geometrically correct position at each scale (same
  kind of position-correctness check rotation needed).
- Re-run this session's own panning-smoothness perf check at 2.0x scale specifically (the
  worst case for per-tile render cost) - confirm the "roughly same total performance" claim
  actually holds and doesn't regress the panning smoothness fixed earlier this session.

## Implemented 2026-09-03

Full staged implementation done in one pass (Design §1-§5 above), diverging from Design §5 in
one deliberate way - see below.

**Shared renderer (MapRender.Shared)**: `TileRenderer.Render`'s whole overload chain gained a
trailing `float scale = 1f` parameter (every existing call site keeps compiling unchanged).
`RenderCore` computes `outputSize = Round(OutputSize*scale)`, `margin = Margin*scale` once and
threads them through `ComputeCoverSet`/`TileTransform`/`DrawFeatures`/`DrawRasterLayer`/
`BlitRasterBackground`/`sink.Finish` - `OutputSize`/`Margin` themselves stay the fixed 256/48
addressing constants, never touched. Every enumerated style-pixel site got `*scale`: line
stroke width + a freshly-allocated scaled dash-array copy (symbolizer objects are never
mutated), circle radius/outline width, building shadow length, polygon-pattern tile width/
height, every `LabelCandidate` pixel field (Size/HaloRadius/WrapWidth/Margin/Dx/Dy/
RepeatDistance/Spacing/PerpendicularOffset) - `MaxCharAngleDelta` deliberately left unscaled
(degrees, not a length). `LineMarkerPlacer.PlaceAlongLine` gained a `tileScale` parameter,
multiplying spacing/offset/the sprite's own blit scale - sprite bitmaps stay native-resolution
(the flagged softness caveat), only their placement/screen footprint grows.

**Phone app (MapyCzWpClientRT)**: `MapViewState`/`IMapViewTransform` gained `TileRenderScale`;
`MapViewTransform` gained `SetTileRenderScale` (clamped/snapped to {1.0,1.5,2.0}) and now
defaults from `TileScaleSettings.Load()` instead of a hardcoded constant.
`RotateAndPanBy`'s `mapSize` now folds in `_tileRenderScale` too (touch-delta pan math has to
match the actual on-screen tile footprint). `RendererModule`'s old `private const int
TileSize` became a computed property (`Round(256 * _tileRenderScale)`) - every one of its ~20
existing `TileSize` call sites (mapSize calcs, AABB tile-loop bounds, DisplayTile's position/
WriteableBitmap sizing, the whole BuildFallback/CropAndUpscale/DownsampleBlockInto fallback
path, now taking `tileSize` as an explicit parameter since those stayed `static`) picked up the
scaled value for free with no site-by-site edits needed beyond that one property. A scale
change is detected and handled exactly like Design §3 said: treated as a zoom-change for
`_activeTiles`/canvas purposes, PLUS a full `_renderCache`/`_cacheOrder`/`_knownEmpty`/
`_labelCache` wipe (same key doesn't differentiate by scale the way it already does by zoom).
`RenderTileAsync` now carries the scale it was enqueued at through to its completion callback
and drops the result outright if `_currentTileRenderScale` has since moved on - closes a real
managed-exception risk (a stale in-flight render's pixel array wouldn't match the new
`WriteableBitmap` dimensions `DisplayTile` would try to write it into). `LabelModule`'s three
`mapSize` calcs got the same `*view.TileRenderScale` fold-in as `RendererModule`'s, so a
label's already-scaled (X,Y) offset (scaled once, at the source, in `TileRenderer`) lands on
the correct screen position relative to its own tile - no other LabelModule change needed.
GPU tile sink (Design §4): went with option (b) as recommended - `GetOrCreateGpuHost` now
sizes the one reusable D2D device/texture for a fixed 2.0x headroom regardless of the live
scale; `D2DTileSink`'s readback/upload code already worked off the CPU `PixelBuffer`'s own
`Width`/`Height` rather than the host's fixed size, so a render at 1.0x/1.5x transparently uses
just the texture's top-left sub-region with no sink-side change needed at all.

**UI control - diverges from Design §5**: built as three `RadioButton`s on
`SettingsPage`'s "Obecné" section (persisted via new `Core/TileScaleSettings.cs`, an
`ApplicationData.LocalSettings` wrapper), NOT a live map-corner chrome module + bus message, a
later, more specific user instruction than Design §5's original chrome-band sketch ("wanted
the tile-scale control as a radio button or slider, placed in app Settings"). No live
`IModuleBus` message exists connecting SettingsPage back to a running `MapView` either -
Settings and the map are separate Frame navigations, each with their own fresh module graph
(`MapPage.xaml.cs` builds a brand new `ModuleBus` every time it's navigated to) - so this is a
genuine "set once, forget" preference: `TileScaleSettings.Save` writes immediately on
`RadioButton.Checked`, and the next `MapPage` navigation's brand new `MapViewTransform` just
reads it back on construction. `SettingsPage.xaml.cs`'s `ScalePanel_Loaded` walks the
`StackPanel`'s `RadioButton` children directly rather than using named fields, since elements
inside a `HubSection`'s `DataTemplate` don't get code-behind fields the way a page's own direct
children do.

Builds clean (`MapyCzWpClientRT` ARM Debug, `Br4Decoder`) - only the pre-existing, unrelated
`APPX1619` splash-screen packaging error present, as in every other build this project. **Not
yet device-verified** - no real-device look at any of the three scales yet, and the plan's own
verification checklist (single-tile eyeball comparison, live in-app scale switching, the
panning-smoothness re-check at 2.0x) hasn't been run.
