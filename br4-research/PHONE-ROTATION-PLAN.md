# Phone map rotation: two-finger gesture, rotated tile grid, rotation-aware labels, compass

Status: **Stages 1-4 implemented 2026-09-02, build clean via real MSBuild, not yet
device-verified.** Stages 5-6 (the real two-finger gesture, rigid-body-rotate-during-gesture
for labels) not started - see "Implementation notes" at the bottom of this file.
`PHONE-APP-PLAN.md`'s Stage 2
("Rotation: rotating canvas for bands 0-2, upright sibling for 3-8") - the one thing queued
before Stage 4 (POI). Scope, per user's explicit request: two-finger rotate gesture, tiles
rotate as a whole (labels re-rendered/repositioned to match), and a compass icon
(bottom-right, shows heading, tap resets to north). Pinch-zoom is explicitly OUT of scope -
noted as a natural follow-on nobody asked for yet.

## Design decisions made (via AskUserQuestion)

1. **Rotation pivot: the gesture centroid** (where your two fingers are), not the fixed
   viewport center. User's explicit choice over the simpler option (which matches the desktop
   TestApp's proven `RenderTransformOrigin="0.5,0.5"` implementation) - this is real, new math
   this codebase hasn't needed before (see Design §2).
2. **Labels during an ACTIVE gesture: rotate rigid-body with the map, snap upright after.**
   The whole label overlay gets the same cheap RenderTransform treatment the tiles get while
   fingers are moving (text visibly non-upright mid-gesture, an accepted approximation), then
   the real debounced rebuild replaces it with correctly-oriented glyphs once the gesture
   settles - same cheap-approximation/precise-recompute split already used everywhere else in
   this project (panning, tile loading).

## Prior art already in this codebase - read before writing new code

**`MapRender.TestApp/MainWindow.xaml.cs`** has a full, WORKING desktop rotation
implementation (discrete ±15°/reset buttons, no gesture): `MapCanvas` gets a `RotateTransform`
with `RenderTransformOrigin="0.5,0.5"`; `PinCanvas` (labels/POI) stays a separate,
never-rotated sibling; `RotateScreenToMap(dx, dy, mapDegrees)` / `RotateMapToScreen(x, y,
mapDegrees)` are the two small shared helpers everything else builds on (screen-space vector
<-> map-local vector, given the current heading); mouse-drag panning was found to be WRONG
once rotation was added (a raw screen-space drag delta stopped equalling a map-space pan) and
fixed by rotating the delta through `RotateScreenToMap` first - a real, already-hit bug to
port the fix for, not a hypothetical.

**Known gap in that implementation, confirmed by reading `UpdateTiles` directly: it does NOT
widen the tile-loading rectangle for rotation** - it uses the plain unrotated
`viewWidth`/`viewHeight` regardless of `_rotationDegrees`. `RENDERER-PLAN.md`'s own Phase 5
section (written for the phone port specifically) names the correct fix explicitly: *"tile the
grid first, then rotate the whole grid... widen the tile loop to cover the axis-aligned
bounding box of the rotated viewport rectangle in map space (up to √2x the tile count at
45°)"* - and `PHONE-APP-PLAN.md`'s own Stage 2 acceptance criterion is literally *"Rotate 45°,
no diamond gaps"*. **The phone port must implement the widening the desktop skipped, not copy
the desktop as-is.**

**`RENDERER-PLAN.md`'s Phase 6 (labels) already worked out how curved text must behave under
rotation**, written before any rotation gesture existed: *"LinePlacer computes the label's
screen-space tangent angle under the current rotation each time it lays a candidate out...
flip reading direction... a strict generalization of the two-versions-0°/180° idea - it
handles any rotation angle."* Point labels have "no equivalent concern... always horizontal in
screen space regardless of heading" - only their POSITION needs to account for rotation, never
their orientation.

## Design

### 1. `MapViewState` needs a rotation field

Add `public double RotationDegrees;` to the shared, read-only `MapViewState` struct
(`Core/IMapModule.cs`) - the same minimal-footprint mechanism `Zoom`/`CenterX`/`CenterY`
already use to reach every module, including the new `CompassModule`. `MapViewTransform` (the
mutable owner, `Map/MapViewTransform.cs`) gains a private `_rotationDegrees` field, a
`ResetRotation()` method (mirrors `ZoomBy`'s shape), and the combined gesture-update method
from §2 below.

### 2. Gesture wiring - `RootGrid` (`MapView.xaml`/`.xaml.cs`)

`ManipulationMode="TranslateX,TranslateY,Rotate"` (adds `Rotate`; deliberately not `Scale` -
pinch-zoom is out of scope). `RootGrid_ManipulationDelta` reads `e.Delta.Rotation` (degrees)
alongside the existing `e.Delta.Translation`, and `e.Position` as the gesture pivot (screen
space, same coordinate space `_displayScale` already applies to for the existing translation
handling).

**The math, given the chosen gesture-centroid pivot**: this frame's screen-space effect is
"rotate by `dTheta` around `pivot`, then translate by `(dx,dy)`" (the standard composition
order used for exactly this class of gesture - Microsoft's own guidance for building a
`CompositeTransform` from `ManipulationDelta` uses the same order: rotate/scale about
`e.Position`, then apply `e.Delta.Translation`). Because rotating around a pivot that ISN'T
the view center also shifts what map point ends up at the view center, `_centerX`/`_centerY`
and `_rotationDegrees` must update TOGETHER from one combined formula, not as two independent
steps (rotate-in-place then pan separately) - solve for the new center by requiring the new
`(center', θ')` screen-mapping to represent the exact same rigid transform of every map point
that "rotate around pivot, then translate" does. **This is the trickiest math in the whole
plan** - work it out and verify it in isolation (see Verification) rather than debugging it
live via trial and error on-device.

Sign conventions - WinRT's `ManipulationDelta.Rotation` vs. WPF/WinRT `RotateTransform.Angle`'s
clockwise convention vs. the desktop's existing `RotateScreenToMap`/`RotateMapToScreen`
helpers' `-mapDegrees` convention - need empirical verification, not an assumption that they
all agree.

### 3. Tile canvas rotation (`RendererModule`)

`_canvas.RenderTransform` becomes a `TransformGroup`: `RotateTransform` (angle = current
rotation) composed with the EXISTING `_canvasTransform` (`TranslateTransform`, from last
session's per-frame-cost fix) - `_canvas`'s own `RenderTransformOrigin="0.5,0.5"` makes the
whole group pivot around the canvas's own center (which equals the viewport center, same as
the desktop's `MapCanvas`, since a bare `Canvas` inside a `Grid` cell stretches to fill it by
default). Tiles keep their absolute local position (`x*TileSize`, unchanged from last
session's optimization) - the group transform converts local -> screen for the WHOLE canvas
at once, still O(1) per frame, now correctly generalized to rotation.

`RepositionCanvas(view)` (added last session) additionally sets the `RotateTransform`'s angle
from `view.RotationDegrees` - still cheap, still safe to run on every single `OnViewChanged`
call regardless of whether the expensive recompute is being debounced.

**Tile-loading AABB widening** (inside the DEBOUNCED `OnViewChangedCore`): compute the
axis-aligned bounding box, in map space, of the ROTATED viewport rectangle - `bboxW =
viewWidth*|cosθ| + viewHeight*|sinθ|`, `bboxH = viewWidth*|sinθ| + viewHeight*|cosθ|` - and
load tiles over that (plus the existing overscan margin), not the plain unrotated
`viewWidth`x`viewHeight` the desktop uses. This is the fix for the "known gap" flagged above.

The tile-queue's `isStrictlyVisible` classification (`PHONE-TILE-QUEUE-PLAN.md`) needs the
same widened rect for its strict-visible test, or tiles near the true corners of a rotated
viewport could misclassify as overscan-only - flagged for a decision at implementation time
(§ Open questions).

`PublishActiveLabels`'s screen-position math (`Canvas.GetLeft(kv.Value) - startX` from last
session) must become rotation-aware too: a tile's absolute local position needs the SAME
rotate-then-translate the canvas itself applies, not just a translate.

### 4. Pan-under-rotation fix (already known - the desktop already hit this exact bug)

Once tiles are visually rotated, a raw screen-space pan delta no longer equals a map-space
pan - true for BOTH a plain one-finger drag once rotation is non-zero, AND the translation
component of the two-finger gesture itself. Port the desktop's proven fix
(`RotateScreenToMap(dx, dy, mapDegrees)` before applying to center). Since §2's
gesture-centroid math already derives a combined center/rotation update per frame, this
should end up as ONE shared code path, not two separate fixes for "pan while rotated" vs. "the
gesture's own translate component."

### 5. Label engine rotation-awareness (`LabelModule`) - the biggest single piece of work

- Every place that computes a screen position from `tile.Left/Top + label.X/Y`
  (`BuildPointPending`) or from global map coordinates via a plain `- startX/startY`
  (`CollectCurvedLabel`/`BuildCurvedInstance`) needs an added rotation step: `screen =
  RotateMapToScreen(mapPos - viewCenterMap, θ) + viewCenterScreen`, generalizing the existing
  pan-only math the same way RendererModule's own position math needs to generalize.
- `CollisionIndex` quad construction is UNCHANGED once anchors are computed in rotation-aware
  screen space: curved-label quads already support arbitrary rotation (per-glyph rotated
  corners); point-label quads correctly stay `AxisAligned` in SCREEN space always (per
  `RENDERER-PLAN.md`'s "upright engine... always horizontal... regardless of heading") - only
  their POSITION needs the rotation term, never their box orientation.
- **The curved-label upside-down flip must move from comparing raw global-space X to
  comparing ROTATED screen-space X.** `BuildCurvedInstance`'s `bool reversed = localEnd.Point.X
  < localStart.Point.X` is only correct today because global space and unrotated screen space
  differ by nothing but a translation (X-ordering survives a translation, not a rotation).
  Needs `localStart`/`localEnd` transformed through the current rotation before the
  comparison - exactly `RENDERER-PLAN.md`'s already-documented design ("computes the label's
  screen-space tangent angle under the current rotation... flips reading direction").
- `LabelSurface`'s world-origin math is built around an axis-aligned overscanned rect in
  (unrotated) screen space. Simplest correct approach: keep the surface's own pixel content
  laid out in screen space AS OF THE CURRENT rebuild (it already bakes in the current pan
  position at rebuild time; baking in the current rotation too is the same kind of "this is
  what changed since we last rebuilt" work) - meaning a rotation change becomes another
  trigger for `RefreshLabels`' existing skip-rebuild check, alongside the pan-budget and
  signature checks it already has. Should fall out as an addition to existing logic, not new
  architecture.
- `RepositionOverlaysNow` (the cheap per-frame translate-only fast path) becomes ROTATE +
  translate, per your Q2 answer: apply the SAME live rotation angle the tile canvas uses to
  `_pointLabelsCanvas`'s and `_labelSurface.Visual`'s own (still independent - see the existing
  "why two transforms" doc comment, unaffected by adding rotation) `RenderTransform`s. This IS
  the "rotate with the map, snap upright after" behavior: old content visibly rotates as a
  rigid body while fingers move (approximate, non-upright text - accepted), replaced by
  correctly-computed upright glyphs once the debounced rebuild lands. Point labels specifically
  benefit from the same trick used for tiles - one `RenderTransform` on `_pointLabelsCanvas`
  rotates every `TextBlock` at once, O(1), no per-element per-frame work.

### 6. Compass module (new)

New `Modules/Compass/CompassModule.cs`, `Band => MapLayerBand.Chrome` - the one band value in
the existing enum nothing uses yet, exactly what it's for. Fixed screen position (bottom-right,
placed via a named Chrome slot in `MapPage`/`MapView`, same "modules ship their own UserControl
into a host-provided slot" pattern `PHONE-APP-PLAN.md` already establishes) - Chrome content
never moves with the map, by definition.

`OnViewChanged(view)`: sets the icon's own small `RotateTransform.Angle` from
`view.RotationDegrees` (sign TBD empirically) - one element, O(1), negligible even called every
frame.

Tap handling needs a new seam: `IModuleContext.View` is read-only by design (modules can't
mutate view state directly, and shouldn't - "modules never reference other modules... Bus
messages or shared services only"). Add a `ResetRotationRequested` message type
(`Core/Messages.cs`), published by `CompassModule` on tap; `MapView` (which already owns
`_transform` and constructs the bus) subscribes to its own message the same way any module
would, calling `_transform.ResetRotation()` + `NotifyViewChanged()`. Matches the existing
one-way message-passing convention exactly - no special-casing needed.

## Staged implementation

Same shape this project has used throughout - seam first, verify with something CHEAP and
controllable, only wire the hardest/newest part (the gesture) once everything downstream of it
is already known-correct.

1. **Plumbing only.** `MapViewState.RotationDegrees`, `MapViewTransform`'s rotation state +
   `ResetRotation()`. No visible behavior change - nothing reads or writes it yet.
2. **Tile canvas rotation, GESTURE-FREE.** Wire the `RotateTransform`+AABB-widening+
   `PublishActiveLabels` rotation-awareness into `RendererModule`, driven TEMPORARILY by debug
   buttons (mirroring the desktop's own ±15°/reset buttons - reusable as an on-device sanity
   check with zero gesture-math risk in the loop yet). Verify: rotate 45°/90°/180°, full
   screen coverage (no diamond gaps at the corners), tile seams stay aligned (one rigid rotate
   of the whole grid, not per-tile).
3. **Label engine rotation-awareness.** `BuildPointPending`/`CollectCurvedLabel`/
   `BuildCurvedInstance`'s position math, the curved-label flip fix, `RefreshLabels`' added
   rotation check. Verified with the SAME debug buttons from step 2 - confirms correct
   position/orientation from a controlled, discrete stimulus before any gesture exists.
4. **Compass module.** Independent of the gesture - only needs `MapViewState.RotationDegrees`
   to exist (step 1). Worth building early: small, self-contained, and gives an always-visible
   on-device readout of whatever steps 2-3 are producing, useful while debugging them.
5. **The two-finger gesture itself** (`ManipulationMode` += `Rotate`, the centroid-pivot math,
   the pan-under-rotation fix) - the hardest, newest math, built LAST, on top of an
   already-verified rendering pipeline. Debug buttons from step 2 can stay or be removed once
   this works.
6. **Rigid-body-rotate-during-gesture for labels** (`RepositionOverlaysNow` gaining a rotate
   term). Could be written alongside step 3, but only really verifiable in motion once step 5
   exists - practically lands last, alongside the gesture's own on-device verification.

## Open questions / flagged decisions for implementation time

- Whether the tile-queue's `isStrictlyVisible` check needs its own AABB widening, or can keep
  using today's generous overscan rect unmodified (probably fine - flagged in Design §3, not
  pre-decided here).
- Compass tap: instant snap to north vs. an animated spin-back. Defaulting to instant (matches
  the existing zoom buttons' own instant behavior) unless you'd rather it animate.
- `ScreenRelative` hillshade light mode's reshade-on-rotate isn't in the phone app yet
  (hillshade is Stage 5, after POI) - but the desktop's own doc comment already flags that a
  continuous drag-to-rotate gesture (which this plan builds) would need real throttling before
  `ReshadeActiveTiles` could safely be reused as-is. Out of scope for this plan; noting now so
  it isn't rediscovered cold when hillshade lands.

## Verification plan

- Step 2's debug buttons: 45°/90°/180°, confirm no diamond gaps, confirm tile seams stay
  aligned (whole-grid rotation).
- Labels: point labels stay upright and land at the geometrically correct rotated position;
  curved/path labels never render upside-down at any tested angle.
- Compass: needle angle matches actual rotation at several angles; tap-to-reset actually zeros
  `_rotationDegrees` and the canvas visibly snaps back to north.
- The real gesture, once wired: the map point under your fingers stays fixed under your
  fingers throughout a slow two-finger rotate - the direct correctness test for the
  gesture-centroid pivot math; drift means a bug in that derivation.
- One-finger panning still works correctly, both at rotation=0 and while rotated (exercises
  the pan-under-rotation fix).
- Re-run this session's own panning-smoothness perf check after rotating 45-90° and panning
  around - confirm the O(1) canvas-transform/debounce work from last session still holds under
  rotation, i.e. this plan shouldn't reintroduce the per-frame stutter that was just fixed.

## Implementation notes (2026-09-02)

**Stage 1 (plumbing)**: `MapViewState.RotationDegrees` (`Core/IMapModule.cs`);
`MapViewTransform._rotationDegrees` + `RotateBy`/`ResetRotation` (`Map/MapViewTransform.cs`).

**Stage 2 (tile canvas rotation, gesture-free)**: `RendererModule._canvas.RenderTransform` is
now a `TransformGroup` of `[_canvasRotateTransform (RotateTransform), _canvasTransform
(TranslateTransform)]` - rotate first (around the view center, in absolute tile-grid/local
space, via `RotateTransform.CenterX/CenterY` rather than `RenderTransformOrigin`, since `_canvas`
has no reliable `ActualWidth/Height` nested in a bare `Canvas`), then translate - both updated
every `RepositionCanvas` call (cheap, O(1), runs unconditionally same as before). Tile-loading
rect in `OnViewChangedCore` widened to the rotated viewport's AABB (`bboxHalfW/H` from
`|cos|`/`|sin|`) - reduces to the exact old rect at RotationDegrees=0. `PublishActiveLabels`
deliberately LEFT UNROTATED (plain translate, as before) - see its own doc comment for why
(LabelModule needs to combine tile position + label-local offset THEN rotate once, not rotate
the tile anchor and the label offset separately). Temporary debug buttons wired in
`MapView.xaml`/`.xaml.cs` (bottom-left: ↶ -15°, "N" reset, ↷ +15°) - remove once Stage 5 lands.

**Stage 3 (label engine rotation-awareness)**: new `LabelModule.RotateAroundViewportCenter`
helper - rotates a point given in UNROTATED screen space around the viewport's own center;
proven algebraically equivalent to RendererModule's local-space canvas transform (see both
methods' doc comments for the substitution). `BuildPointPending` rotates the anchor point
before applying the (still axis-aligned) alignment offset - identity hash still uses the
UNROTATED anchor, preserving pan-invariant incumbency/anti-flicker across pure pans.
`BuildCurvedInstance`'s upside-down flip check now compares ROTATED screen-space X (was raw
global-space X - the latent bug flagged in this plan's Design §5). Each glyph's on-screen angle
now adds `view.RotationDegrees` to its path-tangent angle (cancels out in the
max-angle-delta-between-glyphs check, so that guard is unaffected). `RefreshLabels`' pure-pan
translate shortcut now also requires `view.RotationDegrees == _builtRotationDegrees`, forcing a
real `Rebuild()` on any rotation change - same treatment as a zoom change, since a translate
can't represent either. `RepositionOverlaysNow` (the per-frame cheap path) is UNCHANGED
(translate-only) - fine for now since Stage 3's debug buttons only ever produce discrete jumps
(always a full rebuild), not continuous motion; Stage 6 is what actually needs it to rotate too.

**Stage 4 (compass)**: new `Modules/Compass/CompassModule.cs`, `Band => MapLayerBand.Chrome`,
registered in `Pages/MapPage.xaml.cs`. Self-positions bottom-right via `Canvas.SetLeft/Top`
against `view.ViewportWidth/Height` (BandRoot is a bare `Canvas` - no alignment support, unlike
the Grid the zoom buttons sit in). Needle rotates by `-view.RotationDegrees` (points to true
north, turns opposite the map). Tap publishes new `ResetRotationRequested`
(`Core/Messages.cs`), subscribed by `MapView.xaml.cs`'s `Initialize` (calls
`_transform.ResetRotation()` + `NotifyViewChanged()`) - `IModuleContext.View` stays read-only,
per the plan's original design.

**Verified so far**: builds clean via real MSBuild (ARM/Debug) - `MapyCzWpClientRT.exe`
produced, only the pre-existing unrelated splash-screen-image APPX packaging error present.
**Not yet verified on device** - next step is confirming the debug buttons on a real 1020: no
diamond gaps at 45°/90°/180°, tile seams stay aligned, labels land correctly positioned/
oriented and curved text never renders upside-down.

**Not started**: Stage 5 (the real two-finger gesture - `ManipulationMode += Rotate`, the
gesture-centroid pivot math, the pan-under-rotation fix) and Stage 6 (rigid-body-rotate-during-
gesture for `RepositionOverlaysNow`/point-label canvas/label-surface visual).

## Bug found + fixed after Stage 1-4 device testing (2026-09-02)

**Symptom (user-reported)**: after rotating via the debug buttons, panning made the label
layer visibly drift/transform in the wrong direction relative to the tiles.

**Root cause**: `RepositionOverlaysNow` (the cheap per-frame "baked content + delta translate"
fast path used for a pure pan at unchanged zoom/rotation) applied a PLAIN, unrotated delta on
top of content whose positions already had the current rotation baked in (Stage 3's
`BuildPointPending`/`BuildCurvedInstance` both call `RotateAroundViewportCenter`). Since
`RotateAroundViewportCenter(P, θ) = C + R(θ)(P - C)` is affine, substituting a panned position
`P - Δ` shows the correct incremental update is `-R(θ)·Δ` (the pan delta ROTATED by the current
heading), not `-Δ` itself - applying the unrotated delta was silently un-rotating the already-
rotated content a little on every single pan tick.

**Fix**: new `RotateVector` helper (pure linear rotation of a delta - deliberately separate
from `RotateAroundViewportCenter`, which is affine/point-around-a-center; conflating the two
was the bug). `RepositionOverlaysNow` now rotates each overlay's pan delta by
`view.RotationDegrees` before applying it as the `TranslateTransform`. At rotation=0 this
collapses to the exact old formula. Builds clean; not yet re-verified on device.

## Second bug found + fixed (2026-09-02, same session): pan-under-rotation was still missing

**Symptom**: after rotating via the debug buttons, one-finger panning moved tiles in the wrong
direction. Also reported same time: curved text not overlaying roads correctly after a rebuild
(still under investigation - see below).

**Root cause**: Design §4 of this plan (the desktop's own already-hit-and-documented bug) was
never actually implemented - `MapViewTransform.PanByScreenDelta` still treated a raw screen-
space drag delta as a map-space center delta directly, which is only correct at rotation=0.
Deferred to "Stage 5" in the original staging on the assumption it only mattered once the real
two-finger gesture existed - wrong: the EXISTING one-finger pan (`RootGrid_ManipulationDelta`,
present since before this plan) already needed it the moment any rotation exists, debug
buttons included.

**Fix**: ported the desktop's proven `RotateScreenToMap` fix verbatim into
`MapViewTransform.PanByScreenDelta` - rotate the incoming screen delta by `-_rotationDegrees`
before converting to a `_centerX/_centerY` shift. At rotation=0, reduces to the exact old
formula. Builds clean.

**Still open**: whether curved-label/road misalignment after a full rebuild is a genuinely
separate bug (glyph angle math) or was a downstream symptom of the panning bug above (a
debounced rebuild landing against a view that had already drifted wrong while dragging).
Traced `RotateAroundViewportCenter` against RendererModule's tile canvas transform
algebraically - they're provably identical - so no confirmed second bug yet; needs a device
retest with this fix in first.

## Third bug found + fixed (2026-09-02, same session): LabelSurface's DrawMargin was getting rotated

**Symptom (user-reported)**: rotating clockwise once (no panning at all) immediately shifted
ALL curved road-name labels ~50m northeast; house numbers and place names (point labels)
stayed correctly positioned. Separately: before a rotate's rebuild lands, the label layer
didn't visually rotate the same way the tile layer does - looked like the wrong pivot, or the
wrong direction, or both.

**Root cause of the ~50m shift**: `LabelSurface`'s bitmap buffer has a `DrawMargin`-sized
overscan border baked into its internal pixel layout (`bufferOriginX = -DrawMargin`, a pure
buffer-LAYOUT constant, unrelated to any real map position) - `RepositionOverlaysNow`'s
rotate-the-pan-delta fix (the second bug above) rotated `DisplayedWorldOriginX/Y` DIRECTLY,
which silently bundled this constant margin in with the real pan delta and rotated it too.
Point labels have no such buffer indirection (drawn straight to `Canvas.Left/Top`), which is
exactly why only curved/road labels were affected - this cleanly separates the two bugs by
symptom. Fixed by splitting `LabelSurface`'s tracked state into `DisplayedWorldOriginX/Y`
(rotates with the pan) and a new `DisplayedBufferOriginX/Y` (the margin - must stay unrotated,
now handled as its own separately-derived term).

**Root cause of "doesn't rotate like the tiles yet"**: `RepositionOverlaysNow` never had an
actual rigid-body ROTATE component at all - only ever a translate. During the (normal, real)
window between a rotation change and its debounced rebuild landing, the tile canvas (which has
no such deferred rebuild - `RepositionCanvas` reflects `view.RotationDegrees` unconditionally,
every frame) visibly rotates instantly while the stale label content just sat there
mistranslated. This is Stage 6 - deferred in the original plan on the assumption it only
mattered once the real two-finger gesture existed, but actually needed the moment ANY rotation
change exists, debug buttons included (same wrong assumption as the second bug above).

**Fix**: re-derived the full transform algebraically (`screenTrue = VC + R(Δθ)·(screenBuilt -
VC) - R(θ_now)·Δstart`, VC = viewport center, Δθ = current rotation minus the rotation this
content was actually built for) and implemented it as a `TransformGroup` (`RotateTransform`
around the viewport center, THEN the existing translate) for BOTH overlays. Point labels and
`LabelSurface` now each track their OWN "displayed rotation" separately
(`_pointDisplayedRotationDegrees` / `LabelSurface.DisplayedRotationDegrees`), matching the
existing per-overlay `DisplayedStartX/Y` pattern (needed because the two overlays finish an
async rebuild at different times). `LabelSurface`'s DrawMargin constant is additionally rotated
by Δθ (not θ_now) in its own translate term, since it's part of the same rigid content the new
RotateTransform is turning. Verified algebraically against the θ=0/Δθ=0 baseline (collapses to
the exact pre-rotation formula) and the Δθ=0-general-pan case (collapses to the second bug's
already-verified fix). Builds clean. Not yet device-verified.

## Stage 5 implemented (2026-09-02): the real two-finger gesture, plus pinch-zoom (scope add)

**Scope note**: pinch-zoom was originally flagged "explicitly OUT of scope... a natural
follow-on nobody asked for yet." The user explicitly asked for it alongside the rotate
gesture this round. Asked (AskUserQuestion) whether it should be smooth/continuous (fractional
zoom layered on the integer tile zoom, mirroring how rotation layers on pan - bigger change) or
discrete step-per-pinch (small change, reuses the existing integer `ZoomBy`) - user chose
**discrete step-per-pinch**, the smaller-scope option.

**`MapViewTransform.RotateAndPanBy(pivotScreenX, pivotScreenY, deltaRotationDegrees, dx, dy)`**
- the combined center+rotation update Design §2 flagged as the trickiest math in the plan,
replacing `PanByScreenDelta` entirely (verified to be a strict generalization: dθ=0 collapses
to exactly `PanByScreenDelta`'s already-shipped rotate-the-pan-delta formula; dθ≠0 with
pivot=viewport-center collapses to "rotate in place, center unchanged", matching the debug
buttons' `RotateBy`). Derived via the same `screen(P) = VC + R(θ)(P-C)` convention already
used throughout LabelModule/RendererModule - full derivation is in the method's own doc
comment. Formula: `θ' = θ+dθ`, `C' = C + R(-θ')·[(I-R(dθ))(VC-pivot) - (dx,dy)]`.

**Gesture wiring** (`MapView.xaml`/`.xaml.cs`): `ManipulationMode` gained `Rotate,Scale`.
`RootGrid_ManipulationDelta` now calls `RotateAndPanBy` with `e.Position` as the pivot (the
user's chosen gesture-centroid convention - WinRT already reports this as the manipulation's
own centroid for a two-finger touch) and `e.Delta.Rotation`/`.Translation`, PLUS a discrete
pinch-zoom accumulator (`_pinchScaleAccumulator`, multiplies by `e.Delta.Scale` each tick,
resets at `ManipulationStarted` and after each step) that calls the existing `ZoomBy(±1)` once
it crosses a ±25% threshold - reuses the SAME debounced-recompute path the zoom buttons and
debug rotate buttons already trigger (`OnViewChangedFast` detects `view.Zoom != _currentZoom`
and force-recomputes immediately), no new plumbing needed there.

**Sign convention** (flagged in the plan as needing empirical verification, not yet
device-tested): `e.Delta.Rotation` is used as-is (un-negated), on the assumption WinRT reports
it in the same clockwise-positive convention this whole feature already uses everywhere else
(`RotateTransform.Angle`, `RotateAroundViewportCenter`, `RotateBy`). If the gesture rotates
the map opposite to the actual finger twist on-device, negate `e.Delta.Rotation` at the call
site - everything downstream (RotateAndPanBy, the tile/label rendering) is agnostic to this
sign convention as long as it's fed consistently.

**Debug rotate buttons and PHONE-TILE-QUEUE-PLAN.md's debounce architecture were NOT
touched** - continuous rotation naturally stays within the existing 300ms-quiet-timer path
(RefreshLabels' "rotation changed -> force rebuild" branch only fires when a new
`ActiveTileLabels` message actually arrives, which is itself debounced by RendererModule's
`OnViewChangedFast` - so a continuous two-finger rotate does NOT rebuild labels every frame,
only once the gesture settles or the debounce/overscan trigger fires), same protection that
already existed for continuous panning.

Builds clean. **Not yet device-verified** - next step is testing the actual gesture on the
1020: does the map point under two fingers stay fixed while rotating slowly (the direct
correctness test for the pivot math), does rotation direction match finger twist direction
(sign convention), does pinch-zoom step cleanly without fighting the rotate/pan math in the
same gesture.

**Stage 6 status**: the rigid-body-rotate-during-gesture fix for labels (previously written up
as part of the "third bug" fix, ahead of schedule since it turned out to be needed for the
debug buttons too) already covers this gesture's in-flight window - no additional work needed
here.

## Gesture not registering at all on-device (2026-09-02) - diagnostics added, root cause unconfirmed

**Symptom**: two-finger rotate produces no visible effect at all; pinch-zoom doesn't step the
zoom level either. Both failing together (not just "the math looks wrong") points at the
INPUT side (touches not being recognized as a Rotate/Scale manipulation at all), not the
`RotateAndPanBy`/pinch-threshold math itself - a math bug in one would very unlikely also
silently zero out the other.

**Investigated and ruled out (fairly confident)**: `ManipulationStarted`/`ManipulationDelta`
event wiring IS present in the compiled codegen (`MapView.g.cs`'s `Connect()` assigns both);
no other pointer-capturing/gesture-recognizing code exists anywhere else in the app that could
be stealing touches before they reach `RootGrid`.

**Noted but likely unrelated**: `obj/x86/Debug/Map/MapView.xaml`'s generated codegen is stale
(still shows the pre-gesture `ManipulationMode`) - harmless if the device build/deploy actually
uses the ARM configuration (which DOES have the current codegen, confirmed), but worth a clean
rebuild of whatever configuration Visual Studio is actually deploying if this turns out to
matter.

**Not yet confirmed - genuinely unknown without device data**: whether WinRT is even delivering
a second touch point to `RootGrid` at all, vs. delivering it but computing Rotate/Scale as
near-zero, vs. something else entirely. Added temporary diagnostic logging (`Modules="Gesture"`
in the log) via the SAME `ILog`/`Debug.WriteLine` mechanism this project's l1020perflog*.txt
captures already use:
- `PointerPressed`/`PointerReleased`/`PointerCanceled` on `RootGrid` - logs pointer id, device
  type, and running active-pointer count, to directly answer "does a second touch even arrive."
- `ManipulationStarted` - logs the active pointer count and gesture start position.
- `ManipulationDelta` - logs rotation/scale deltas AND cumulative values (only when non-trivial,
  to avoid flooding the log during plain one-finger panning) plus `PointerDeviceType`.

Next step: capture a device log while performing the two-finger rotate/pinch gesture and read
back what actually happened at the input level before changing any more code blind.

## Gesture confirmed working; continuous-rotate performance fix (2026-09-02, same session)

**Gesture itself works** ("it started working now" - the earlier "does nothing" report turned
out to be transient/unrelated to the diagnostics added to chase it).

**New symptom**: rotating with two fingers only visibly moved the map AFTER releasing, not
continuously during the gesture - while the debug button (manually clicked, ~8/sec) stayed
smooth. Two likely-compounding causes identified and fixed:

1. **Self-inflicted**: the diagnostic logging added last round to debug the "gesture does
   nothing" report called `Debug.WriteLine` (via `ILog.Info`, string-concatenation-heavy) on
   EVERY `ManipulationDelta` tick while actively rotating - i.e. exactly the high-frequency
   real-touch scenario now reported as slow. Its job was done (confirmed the gesture pipeline
   receives real Rotate/Scale deltas), so removed entirely (`RootGrid_PointerPressed/Released/
   Canceled` handlers, the `_log`/`_activePointerCount` fields, and the per-delta log call) -
   XAML's pointer-event wiring reverted alongside it.

2. **Real, independent perf bug**: `LabelModule.RepositionOverlaysNow`'s Stage 6 rigid-rotate
   term (added earlier this session) allocated a FRESH `TransformGroup` + `RotateTransform` +
   `TranslateTransform` on EVERY call, for BOTH label overlays - invisible when driven by the
   low-frequency debug buttons (~8 clicks/sec, well within budget) but real, measurable
   per-frame cost once driven by actual continuous two-finger touch input (much higher event
   rate). This broke the SAME "mutate a persistent transform in place, zero per-frame
   allocation" discipline `RendererModule._canvasTransform`/`_canvasRotateTransform` already
   established (see their own doc comments) - the tile canvas had no equivalent lag because it
   was never guilty of this. Fixed by hoisting `_pointRotateTransform`/`_pointTranslateTransform`/
   `_surfaceRotateTransform`/`_surfaceTranslateTransform` to persistent fields, created once in
   `CreateLayerVisual` and only ever mutated in place afterward - matches user's own diagnosis
   ("just transforming the tiles around isn't performance heavy... I can quickly click the
   manual button and get smooth ~8/sec" - correctly identifying RendererModule's own per-frame
   work as NOT the bottleneck).

Builds clean. Not yet re-verified on device - next step is confirming the two-finger rotate
now tracks smoothly in real time, not just at release.

## Loading spinner added (2026-09-02, same session, user request alongside gesture testing)

New `Modules/Spinner/SpinnerModule.cs`, `Band => MapLayerBand.Chrome`, top-left. One combined
indicator (not two separate ones) - visible while EITHER `ActiveTileLabels.TilesInFlight`
(RendererModule's existing "tiles still loading" flag, already used by
PHONE-LABEL-PERF-PLAN.md's fix #1 to defer expensive rebuilds - covers the "zoom gesture
loading new tiles" case) OR a new `LabelRebuildStateChanged` message (published by
`LabelModule.SetResolveInFlight` - covers the "re-rendering labels for the new rotation" case,
and any other label rebuild trigger). Dashed `Ellipse` + `RotateTransform`, driven by a
`DispatcherTimer` (started/stopped with visibility, not left running while hidden) - matches
this codebase's established DispatcherTimer-over-Storyboard convention. Registered in
`Pages/MapPage.xaml.cs`. Builds clean, not yet device-verified.
