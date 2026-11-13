# How the real mapy.cz renderer decides what to draw, where, and what to skip

Reverse-engineered from `wasm decomp files/release-sym-v1.13.11-lib-maps-mt.dcmp` (a
symbol-preserved build, so real C++ class/method names survive). Every claim below cites the
function it came from. Written 2026-08-28 in response to "check the wasm and write me a
precise and descriptive flow ... to not miss anything", after two attempts to fix label
flicker by local reasoning both failed.

**The one-sentence answer to the flicker question:** the real engine never recomputes label
placement for the live view. It builds a *whole new collision scene* on a worker thread, keeps
the *old* one on screen meanwhile, compares the two by a config hash, and if they differ,
migrates from old to new over several frames with a 200 ms per-label cross-fade — and objects
present in both scenes are never re-arbitrated at all. Placement is a persistent object graph
that is *edited*, not a per-frame computation that is *repeated*.

---

## 0. The object model (this is the part that matters most)

| Real type | Lifetime | What it is |
|---|---|---|
| `CCollisionObject` | Lives as long as its feature/tile does | One thing that can collide. Owns its static order, zoom band, and collision context. Identity = **pointer**. |
| `CCollisionInfo` | Per object | Its boxes (`AddBox`), margin, layer, collide-with mask, repeat-text hash, min repeat distance. |
| `CAnchor` | Persistent, per label instance | Holds a **current** geometry and a **next** geometry, plus a fade alpha. |
| `CLineAnchorStorage` | Persistent, shared **per line part**, looked up by hash | All anchors belonging to one part of a line. |
| `CLinePart` / `CLineCollection` | Persistent, registered per tile fragment | Doubly linked (`GetPrevPart`/`GetNextPart`) into whole roads. |
| `CMultipartLine` | Per text object | The assembled chain of parts, with per-part lengths and one global segment array. |
| `CCollisionScene` | One per *resolve*, double-buffered | A sorted snapshot + quadtree + results. |
| `CCollisionScenesTransition` | Transient | The migration from one scene to the next. |

Nothing in this list is rebuilt per frame. A render frame *reads* it.

---

## 1. Per render frame — `CMapCollisionLayer::OnStartRenderFrame` (func5560)

This is the only thing that happens every frame. It does **not** resolve collisions.

1. Lock the layer.
2. If enabled, and the scene version it last enqueued (`field 56`) differs from the current
   version, and no update is already pending (`field 52`), and the worker mutex is free →
   construct the *inputs* for a new scene and stash them; clear the "dirty" flag (`field 45`).
3. `EnqueueCollisionSceneUpdate` (func5562).
4. If a newly finished scene is waiting (`field 208`) and it isn't the one already displayed
   (`field 124`) → drive its transition (`invoke 3891`, budget `2`), and when
   `IsFullyActivated` returns true, promote it to be the displayed scene.
5. Otherwise keep driving the *current* scene's transition, same 2 ms budget.

So: the frame renders whatever the current scene says, and spends at most ~2 ms nudging an
in-progress migration forward.

## 2. Scheduling the rebuild — `EnqueueCollisionSceneUpdate` (func5562)

Posts `DoCollisionSceneUpdate` to a **thread pool** (`CThreadPool::AddTask`), records the
scene version it was enqueued against, sets the pending flag. Collision resolution is
off-thread work, coalesced by version — panning fast does not queue up N rebuilds.

## 3. Building a scene — `CCollisionScene::Init` (func3235)

Given the candidate object list and the current zoom:

1. **Zoom filter.** Each object passes only if `CCollisionObject::IsActiveOnZoom(obj, zoom)`
   (func2968):
   ```
   z = obj.field24;            // the object's own zoom
   active = (z == 0) || (zoom - z >= -0.5 && zoom - z < 0.5);
   ```
   i.e. `field24 == 0` means "all zooms", otherwise the object is live only within ±0.5 of its
   own zoom. This is the "how much is on screen" filter — it is a **zoom band**, not a count
   cap. There is no "max N labels" anywhere.
2. Copy survivors into the active array.
3. **Sort** — an explicit `introsort` over `CCollisionObject::CollisionOrderComparator`
   (func3237):
   ```
   compare staticOrder  (u64, field 8)   ascending
   then    dynamicOrder (u64, field 16)  ascending
   then    pointer address
   ```
4. **Config hash.** While sorting/walking, fold every object's order words into an FNV-1a-64
   accumulator (prime `1099511628211`), seeded with the zoom bits. This becomes
   `CMapCollisionScene::GetCfgHash`. *This hash is the flicker prevention.*
5. Allocate a fresh quadtree (`Utils::Spatial::TQuadTree`).

`staticOrder` packing — `CCollisionObject::SetStaticCollisionOrder` (func2967):
```
field8 = (layer << 62) | ((major & 0x7FFFFFFF) << 31) | (minor & 0x7FFFFFFF)
```
`minor` is **content-derived, never visit-ordered**: e.g.
`CPointPoiRenderObject::UpdateDynamicCollisionOrder` (func6510) sets it from
`CSameMarkPoiGroup::GetPoiOrder(poiId, …)`, keyed on the POI's stable id, and folds a
group-size term into `major`. `DisablePositionSearch` (func6491) forces `(layer=2, 0, 0)`.

## 4. Resolving — `CCollisionScene::ProcessCollisionObjects` (func3255)

Walks the **sorted** array in order; for each object calls its virtual resolve
(`vtable+12`). Lowest static order goes first and therefore wins. Two independent rejection
queries, kept separate:

- `IsCollision(scene, info, tolerance)` (func3250) — quadtree broadphase then
  `CCollisionBox::Intersect` (func3191), a true **OBB / SAT** test. Margin is applied as real
  per-edge displacement via `CCollisionBox::UpdateMarginVectors` (func3190).
- `IsRepeatDistanceCollision(scene, info, tolerance)` (func3248) — same-`GetRepeatTextHash`
  siblings closer than `GetMinRepeatDistance`. Distinct from overlap: it thins repeats of the
  *same string*, not overlapping different labels.

Accepted objects are inserted via `AddCollisionInfo` (func3252). The loop checks a
`CCancellationToken` **every 20 objects** and abandons cleanly if a newer scene supersedes it.

## 5. Deciding whether the new scene even matters — `DoCollisionSceneUpdate` (func5563)

After the worker finishes:

```
newHash = CMapCollisionScene::GetCfgHash(newScene)
if (newHash != oldHash) { ...prepare transition (B_m)... }
else                    { clear pending flag; DO NOTHING }
```

**If the config hash is unchanged, the new scene is discarded and the displayed scene is left
completely untouched.** Same inputs ⇒ byte-identical output ⇒ nothing on screen moves, because
nothing is re-decided. Panning without crossing a zoom band or loading/dropping features
produces an identical hash, so the labels are *literally the same objects in the same places*.

## 6. Migrating — `MakeSceneTransitionFrom` (func3228) + `CCollisionScenesTransition::Update` (func5486)

`MakeSceneTransitionFrom(newScene, oldScene)` builds an `unordered_set` of the new scene's
objects, then diffs **by pointer**:
- in old but not new → **deactivate** list
- in new but not old → **activate** list
- in both → *untouched, not re-arbitrated, not re-animated*

`Update(transition, animate, budgetMs)` then, per frame:
1. `dt` = real elapsed ms since last update (16 ms on the first call).
2. Advance fade animations (`vtable+28`) for objects already animating; drop finished ones.
3. Activate pending objects (`vtable+16`), starting fades — **time-budgeted**: every 50
   objects it checks elapsed against the budget and returns, resuming from a stored cursor
   (`field 0`) next frame.
4. Deactivate departing objects (`vtable+24`), same 50-object budget granularity.

`IsFullyActivated` (func5489) reports when both cursors have reached their ends.

## 7. Fading — `CAnchor` (func5507–5516), `CLineAnchorStorage::UpdateFadeAnimation` (func6039)

Each `CAnchor` holds **current** geometry (field 8) and **next** geometry (field 20):
- `SetNextAnchorGeometry` stages a new placement.
- `IsCurrentGeometryHashEqualTo(hash)` — if the new placement hashes equal to what is already
  displayed, nothing changes at all.
- `MakeNextAnchorGeometryCurrent` promotes it.
- `FadeOut` retires one.
- `CAnchor::UpdateFadeAnimation(dt)` → `geometry->UpdateFade(dt, **200.0f**)` — a **200 ms**
  fade. `CLineAnchorStorage::UpdateFadeAnimation` runs this across all repeat anchors
  (stride 32) and single anchors (stride 40) and ANDs their "settled" flags.

A label therefore never pops in or out. Worst case it cross-fades over 200 ms.

## 8. Where line labels get placed — `CAnchorGeometryUpdater::GenerateMissingAnchors` (func5545)

Note the name: **GenerateMissing**. Anchors already present are not regenerated.

- **No repeat configured** (`SetAnchorRepeatCfg`, func5544, treats `repeatDistance < 1.0f` as
  "off" and raises the field-116 flag): ONE anchor, `GetPosAtDistance(line, totalLength*0.5)`
  — dead centre of the whole multipart line; `GetLinePartStart` converts it to (part,
  part-local offset).
- **Repeat configured**: loop the multipart line's parts and call
  `GenerateRepeatAnchors(step, GetLinePartLength(line, partIndex))` — **per part, from that
  part's own length**. Never the merged whole-line length.

`GenerateRepeatAnchors` (func5525):
```
if (partLength < step * 0.5) -> no anchors
count = round(partLength / step)
count == 1 -> one anchor at partLength * 0.5
else       -> count anchors at (partLength / count) * (i + 0.5)     // centres, not starts
```

The **step** (`SetAnchorRepeatCfg`, field 132) is:
```
step = (textWidth + repeatDistance) * ZoomToMercatorsPerPixel(refZoom)
refZoom = (zoom >= 20) ? 20 : roundUpToMultipleOf4(zoom)      // zoom==0 treated as 20
```
— a **world/Mercator distance calibrated at a fixed reference zoom**, not a pixel count at the
current zoom. (Still uncalibrated against our pixel space; see RENDERER-PLAN Stage B6.)

Anchors are per part, but the **text is not**: `CMultipartLine::GetNextSegment`/`GetPrevSegment`
(func5500/5501) index one flat segment array spanning the entire chain, so glyph layout crosses
part boundaries freely. `CCollisionObjectOnLine::GetLineParts<CTextOnLine>` (func6217) walks the
part chain both directions, pairing each part with its **shared, hash-keyed** anchor storage
(`GetSharedAnchorStorageHash`) from a global register — which is why a part's anchors survive
across scenes and across the part's neighbours coming and going.

---

## 9. Full decision flow, condensed

```
tile decoded ──> features create PERSISTENT CCollisionObjects + CLineParts
                 (line parts linked to neighbours; anchor storages shared by part hash)

every frame (OnStartRenderFrame):
  ├─ if scene inputs changed since last enqueue -> EnqueueCollisionSceneUpdate (thread pool)
  └─ spend <=2ms advancing the active CCollisionScenesTransition

worker (DoCollisionSceneUpdate):
  ├─ CCollisionScene::Init
  │    ├─ FILTER: IsActiveOnZoom  (|zoom - obj.zoom| < 0.5, or obj.zoom == 0 = any)
  │    ├─ SORT:   introsort by (staticOrder, dynamicOrder, pointer)
  │    └─ HASH:   FNV-1a-64 over zoom + every object's order words
  ├─ ProcessCollisionObjects  (in sorted order, lowest wins)
  │    ├─ SKIP if IsCollision            (quadtree -> OBB/SAT, margin as edge displacement)
  │    └─ SKIP if IsRepeatDistanceCollision (same repeat-text hash within min repeat distance)
  │       (cancellable every 20 objects)
  └─ if newHash == oldHash -> DISCARD the new scene, change nothing
     else                  -> PrepareTransitionFrom(old)

transition (spread over frames, 50-object chunks, time-budgeted):
  ├─ objects in BOTH scenes -> untouched, keep current placement
  ├─ objects only in NEW    -> activate, fade in over 200ms
  └─ objects only in OLD    -> deactivate, fade out over 200ms
```

## 10. What this means for `MapRender.TestApp` (diagnosis, no code changed yet)

Our renderer differs structurally in ways that *individually* produce flicker:

1. **No persistence.** Every `RefreshLabelsCore` destroys and rebuilds every candidate. The
   real engine's diff is by pointer identity over objects that outlive the frame; we have no
   identity that survives a rebuild, so "present in both" — the case that makes the real engine
   do *nothing* — cannot even be detected. Making `minor` a stable hash (already done) fixes
   the *ordering*, but the arbitration still re-runs from scratch every time.
2. **No config-hash short-circuit.** We re-arbitrate unconditionally. The real engine's single
   biggest anti-flicker mechanism is refusing to swap when the hash matches. We have no
   equivalent, so any change anywhere re-decides everything everywhere.
3. **Collision is tested in live screen space.** Our quads are built from the current pan
   offset, so a borderline pair's SAT result can flip on sub-pixel movement — a label at the
   edge of fitting will oscillate as you pan. The real engine resolves into a scene that is
   fixed until the next hash change; the view moving does not re-run any test.
4. **No fade, no hysteresis.** Every accept/reject is an instant pop. The real engine has a
   200 ms cross-fade and a "next geometry equals current geometry" early-out per anchor.
5. **Tile-set churn changes the inputs.** Our chains are reassembled from `_activeTiles` each
   pass, so parts appear/disappear and the candidate set genuinely changes — which in the real
   engine would be a real scene change too, but there it costs a 200 ms fade of *only* the
   affected objects, not a re-decision of the whole screen.

Point 3 is the most likely cause of the *house numbers* specifically (dense, uniform, many
borderline pairs); points 1+2 explain why road names still move even after the ordering fix.

The fix that follows from this is not another local tweak: it is to give candidates a
persistent identity across rebuilds, keep the previous frame's accepted set, and only
re-arbitrate when the input set actually changes — i.e. port §5's hash short-circuit and §6's
carry-over-if-present-in-both, in that order. Fades (§7) are optional polish on top.

---

## 11. What was actually ported (2026-08-28) and how it was verified

Three changes in `MapRender.TestApp/MainWindow.xaml.cs`, addressing §10 items 1–3.

**ANTI-FLICKER #1 — pan-invariant collision space** (§10 item 3). Every candidate's collision
geometry is now built in "collision space": the global map pixel position rotated by the
current rotation about a *fixed* origin, with **no view translation at all**. Screen space is
recovered at draw time by adding one constant per frame:
```
screen  = R(global - viewCentreGlobal) + viewportCentre
collide = R(global)
=> screen = collide + K,   K = viewportCentre - R(viewCentreGlobal)
```
`K` is identical for every label in a frame, so it cannot change any relative geometry. Point
labels store their origin in collision space; curved glyph matrices map local→collision and get
`Matrix.Translate(K)` appended when drawn. Panning can no longer perturb a borderline SAT pair.

**ANTI-FLICKER #2 — config-hash short-circuit** (§5). Fold zoom, rotation, candidate count and
every candidate's `(identity, staticOrder)` into one FNV-1a-64 value; if it matches the previous
pass, skip arbitration entirely and redraw exactly the previously accepted set.

Two real bugs were found here by testing rather than reasoning, both worth recording:
- The fold was initially applied *in list order*, but list order depends on incumbency, which by
  definition differs between the first and second pass — so two byte-identical frames still
  hashed differently and the short-circuit never fired. Fixed by combining the per-candidate
  contributions **commutatively** (xor-fold), so the hash is order-independent.
- Identities are **not unique**: adjacent tiles routinely emit the same label at the same global
  position, so several pending entries share one identity. Arbitration keeps one (the duplicates
  collide with the winner), but the first reuse implementation accepted *every* entry whose
  identity was in the previous accepted set — a reused pass rendered **325 curved instances /
  3016 glyphs** where arbitration had produced **106 / 962**, i.e. it flashed roughly three times
  the labels. Fixed by honouring each accepted identity at most once per pass.

**ANTI-FLICKER #3 — incumbency** (§6). Candidates that won the previous pass sort ahead of
newcomers regardless of static order, so a label already on screen is not evicted merely because
a newly loaded tile contributed a higher-priority neighbour. This is the local stand-in for the
real engine's "objects present in both scenes are never re-arbitrated". It self-clears on zoom
change, because identities derive from zoom-dependent global pixel coordinates.

**Verification.** A scripted real pan gesture (three separate drags at constant zoom over the
running app, `scratchpad/pantest.ps1`) now yields three consecutive rebuilds that are all
`arbitration=REUSED` with byte-identical output each time:
```
point=715cand(-543collide)  curved=61cand(106placed,-425collide)  glyphs=962  drawTextCalls=392
```
against `resolved` on the first pass with the same numbers — i.e. panning without a tile-set
change now provably cannot alter a single label. Rebuild time also drops from ~657 ms to ~330 ms
on reused passes. When the tile set genuinely changes (observed: 24 → 30 tiles mid-pan) the pass
correctly reports `resolved` and re-arbitrates. `Br4Decoder.exe collisiontest` remains 5/5,
including the order-independence case.

**Not done**: fades (§7). Every accept/reject is still an instant pop, so a genuine scene change
(new tiles arriving) still changes labels abruptly rather than cross-fading over 200 ms.

## 12. Line markers as collision obstacles (2026-08-28)

Reported: a bike route's name sometimes drew across the bike icon repeating along that same
route. The real renderer has no such problem because markers are ordinary collision objects
there - `CCollisionObjectOnLine::GetLineParts` is instantiated for **both**
`MapControl::DynamicMap::CMarkerOnLine` (func6144) and `CTextOnLine` (func6217), so a marker and
a label along one road contend through the same scene.

Ported, with one deliberate asymmetry: unlike a label, a marker **cannot lose**. By the time the
label pass runs, `LineMarkerPlacer` has already rasterized it into the tile bitmap, so it is not
a candidate - it is an obstacle. Implementation:
- `MarkerPlacement` (new) records each blitted sprite's centre in the same GLOBAL display-tile
  pixel space `LabelCandidate.Polyline` uses, plus its half-extents and its blit angle.
- `LineMarkerPlacer.PlaceAlongLine` optionally reports each sprite it draws; `TileRenderer` gains
  an overload that returns them alongside labels; `MainWindow` caches them per tile in
  `_activeMarkers`/`_markerCache`, mirroring the label cache's lifecycle exactly (including the
  pixel-cache-hit restore path, which would otherwise silently lose them).
- `CollisionIndex.AddObstacle` inserts without testing and never rejects. Markers go in **before**
  any text is arbitrated, as oriented boxes: centre rotated into the pan-invariant collision
  space, box turned by the sprite's own angle **plus** the map rotation (the tile bitmap the
  sprite lives in is itself rotated on screen).
- Marker positions fold into the config hash, so a changed marker set correctly invalidates the
  reuse short-circuit.

Measured on the same real view: **638 marker obstacles**; point labels rejected 543 -> 550 and
curved instances placed 106 -> 96 (rejected 425 -> 433) - i.e. ~17 labels now yield to an icon
they previously overlapped. Pan stability is unaffected: three consecutive pan gestures still
produce three `REUSED` passes with byte-identical output. `collisiontest` remains 5/5.

### 12a. Sliding instead of dropping

Treating markers as absolute obstacles had the failure mode predicted when it shipped: a bike
route's name disappeared entirely wherever the route's own repeating bike icon sat on it. A name
losing to its own route's icon is the worst possible outcome - the icon is *why* the name matters.

Fixed by making marker avoidance a **placement** decision at collect time rather than a
**rejection** at arbitration time: if an instance overlaps a marker, it steps along its line in
whole-character increments - rightward first, so it reads as the name nudging a few characters
along - up to `MaxMarkerAvoidSteps` (6) each way, taking the first offset that clears the icons.
If nothing clears within that range it keeps its original placement and takes its chances in
normal arbitration.

Two design points that matter:
- It is tested against a **marker-only** index (`_markerIndex`), never the main one. The chosen
  offset then depends solely on icon positions, so it is identical on every rebuild and survives
  the reuse short-circuit intact. Testing against the main index would make the offset depend on
  which labels happened to be placed first - reintroducing exactly the order-dependence §11
  removed, and worse, the reuse path would redraw a placement arbitration never chose.
- `CollisionIndex.Overlaps` was split out of `TryPlace` (query without insert) to support this.

**Cost, and how it was contained (12a).** Naively rebuilding the instance for each candidate offset
pushed the curved pass from ~90 ms to ~400 ms - glyph layout is far too expensive to repeat a
dozen times per label. A coarse single-quad approximation of the text window (chord between the
start and end arc, displaced by the perpendicular offset, text height) now gates the precise
test in both places: it rejects hopeless offsets before any glyph work, and - because the coarse
box strictly contains the glyph boxes, so "coarse clear" proves "precise clear" - it also gates
the initial check, making the common case (no icon near this instance) one box query instead of
one per glyph. Curved pass: 397 ms -> 232 ms -> **~115 ms**, i.e. back to roughly the
pre-marker baseline, with **101-102 curved instances placed** versus 96 when markers simply
suppressed them. `collisiontest` still 5/5; `REUSED` passes still byte-identical.

## 13. Repeat step calibrated, lone-label centring, and real line breaking (2026-08-28)

Three separate mismatches reported against real mapy.cz screenshots, all now addressed.

### 13.1 Stage B6 — the repeat step finally has the real formula

`SetAnchorRepeatCfg` (func5544) computes the step as a world distance:
```
stepWorld = (textWidth + repeatDistance) * ZoomToMercatorsPerPixel(referenceZoom)
referenceZoom = min(20, roundUpToMultipleOf4(zoom))
```
Mercators-per-pixel halves per zoom level, so converting back to pixels at the zoom actually
being drawn collapses to a power of two:
```
stepPixels = (textWidth + repeatDistance) * 2^(zoom - referenceZoom)
```
That also explains the design intent: line length in pixels scales with `2^zoom` as well, so the
**number of repeats along a given road is zoom-invariant**.

Implemented as `RepeatStepPixels`, replacing the old `max(textLength, spacing)` placeholder.

**`AnchorZoomOffset` is an empirical calibration, not a derived value** - stated plainly because
it is the one number here that is not backed by the disassembly. Taking this project's display
zoom literally gives a far denser result than mapy.cz shows (display zoom 17 -> reference zoom
20 -> factor 1/8 -> step ~44px), which means this renderer's display-zoom numbering does not line
up with the zoom the real engine feeds the formula. That mismatch was never resolved from the
disassembly. `AnchorZoomOffset` absorbs it and is the single value to tune when comparing side by
side: **larger = sparser, smaller = denser, each +1 doubles the spacing.** Currently `2`, chosen
to bring route names back to roughly mapy.cz's density after per-part anchoring had made them
noticeably sparser.

Measured: curved instances placed 101 -> **128**, glyphs 882 -> 1023.

### 13.2 A lone label now centres on the street, not on one part

Reported: short straight streets carrying a single name (V Rybníkách, Kostelní, Nad Školou) had
it visibly off-centre - while others looked fine. The difference is whether the street crosses a
tile boundary. Anchors are generated per part (§8), so a street made of a 150px part and a 100px
part put its one anchor at the centre of the 150px part, i.e. centred on a fraction of the
street; a street lying inside one tile is a single part and looked correct.

Fix: when the whole chain yields exactly **one** anchor, place it at the chain's centre instead.
Per-part anchoring is what keeps positions stable while panning and is kept for the repeating
case, but for a lone label there is no stability argument to make - and centring on the street is
what mapy.cz shows.

### 13.3 Real line breaking - `CComplexText::LayoutLines` (func5439)

The rule is **not** "break whenever the line would exceed wrap-width", which is what WPF's
`FormattedText.MaxTextWidth` does and what this renderer had been relying on. The real loop breaks
only when it reaches a **wrap character** (a space) at a point where the width accumulated since
the start of the line **already exceeds** wrap-width - and it then breaks at the **previous**
space, not the current position. A word longer than wrap-width is never broken, because there is
no break character inside it; hence the real renderer never ellipsizes here.

All three reported cases follow directly, and the port reproduces each exactly:

| text (wrap-width 80) | mapy.cz / now | previously (WPF) |
|---|---|---|
| `zdravotní středisko` | one line | two lines |
| `smuteční síň` | one line | two lines |
| `Nanebevzetí Panny Marie` | `Nanebevzetí` / `Panny Marie` | `Nanebev...` / `Panny` / `Marie` |

`zdravotní středisko` stays on one line because at its only space the accumulated width is just
`zdravotní` (~50px), under 80 - and the remainder then has no further space to break at.
`Nanebevzetí Panny Marie` breaks after `Nanebevzetí` because the space after `Panny` is the first
one reached with the width already over 80, and the break is taken at the *previous* space.

Implemented as `WrapText`, using the same cached `MeasureChar` advances the curved engine uses so
wrapping and placement agree on widths; `MaxTextWidth` is deliberately no longer set, since it
would re-apply WPF's rule on top of the correct one.

**Verification.** Pan stability is unaffected - three pan gestures still give three `REUSED`
passes with byte-identical output (`715cand(-554collide) 59cand(128placed,-898collide)
glyphs=1023`). The wrap algorithm was checked against the three real strings above before
building. `collisiontest` remains 5/5.

## 14. Anchor alignment was inverted (2026-08-28)

Reported: point labels sitting too far left, and some too high - "the left corner should be
where the center currently is", and for one railway-station label "the left corner should be
where the right corner currently is".

`horizontal-alignment` / `vertical-alignment` in these style files follow the Mapnik lineage,
where the value names **where the text sits relative to the anchor point**, not which edge of
the text is pinned to it:

| value | meaning | offset to text's left/top edge |
|---|---|---|
| `left` | text sits to the LEFT of the point | `-width` |
| `right` | text sits to the RIGHT of the point | `0` |
| `middle` | centred on the point | `-width / 2` |
| `top` | text sits ABOVE the point | `-height` |
| `bottom` | text sits BELOW the point | `0` |

Both axes were implemented the other way round (`left`->0, `right`->-width, `top`->0,
`bottom`->-height), so every `right`-aligned label was drawn a full text width too far left and
every `bottom`-aligned one a full text height too high. `middle` is symmetric and was never
affected, which is why the error looked selective rather than global.

Confirmed against real data rather than assumed: `Br4Decoder.exe labeltest` (extended here to
print alignment and wrap-width per candidate) resolves **"Dohnálkův park" to
`vertical-alignment="bottom"`** - and it was the label reported as drawn too high by about one
text height, exactly what `-height` instead of `0` produces. 275 of 2450 real textsymbolizers
use `bottom` and 63 use `right`, so neither was a rare path.

**Still open after this fix**: the reported "*most* are offset too much to the left" is only
explained for the `right`-aligned subset. The dump shows the large majority of candidates -
including every house number - carry an explicit `horizontal-alignment="middle"`, whose `-w/2`
is symmetric and unchanged by this fix. If labels still look systematically left-shifted, the
cause is elsewhere (anchor derivation rather than alignment) and needs a specific named label to
chase down.

### 14a. …and a self-inflicted double-centring on top of it

The alignment inversion in §14 explained the `right`/`bottom` cases but not the reported "most
are offset too much to the left". Tracing the four labels named in that report - `skatepark`,
`ZUŠ`, `smuteční síň`, `Nanebevzetí Panny Marie` - through `Br4Decoder.exe labeltest` showed
what they actually have in common: **all four carry `wrap-width="50"`**. Two of them are
`horizontal-alignment="middle"` and two have none, so alignment was never the cause.

The cause was the wrap rewrite in §13.3. That change stopped setting
`FormattedText.MaxTextWidth` (correctly - WPF's own wrapping is the wrong rule) but left
`TextAlignment = Center` in place for any label with a wrap-width. `TextAlignment` only has
meaning relative to a layout box, and that box IS `MaxTextWidth`; with it left at its default of
0, WPF centres every line about the **origin**. That then compounds with this renderer's own
`-width/2` horizontal anchor offset, so the text is centred twice and lands half a width too far
left - precisely "the left corner should be where the center currently is".

Fix: only align when there is actually more than one line to align, and give it a real box sized
to the text's own natural width (`MaxTextWidth = measured width + 1`, the +1 guarding against a
float-rounding re-wrap). Single-line text gets no alignment at all, so its left edge stays
exactly at the origin.

Worth keeping in mind for this codebase: `MaxTextWidth` and `TextAlignment` are a pair in WPF.
Setting either alone silently changes where text lands rather than failing.
