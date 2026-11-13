# Phone label-pipeline perf: findings and optimization plan

Real-device measurement (Lumia 1020, 1280x768, forced 1:1 tile rendering) of `MapyCzWpClientRT`'s
initial-view load, using the `MapRender.Perf.PerfCounters`/`PerfFlusher` instrumentation added
2026-08-31 (see `PHONE-TEXT-RASTER-PLAN.md` for that instrumentation's own design notes - this
file is the analysis of what it found, and the fix plan that follows from it).

**Status: analysis complete, fix NOT YET implemented.** This is the "before" document - update
it (or add a dated section) once the coalescing fix lands and is re-measured.

## Symptom

Initial view load on the Lumia 1020 took ~25s, feeling frozen. Two per-flush-window log tables
(`Lumia1020perflog2.txt`, ~53s wall clock across 10 flush windows) were captured and analyzed.

## Headline finding: UI-thread saturation, concentrated in two functions

UI-thread busy % climbs steadily as the load progresses across the 10 flush windows:

```
28% -> 54% -> 80% -> 82% -> 89% -> 89% -> 93% -> 95% -> 69% -> ...
```

(last 2 windows are past-initial-load overscan fill-in per the user's own read of the log, not
the freeze itself - included in the sums below but not part of the "climbs steadily" story.)

Summed across all windows: **~38.7s of UI-thread work in ~53s of wall clock**. Breakdown:

| Phase | Total UI time | Share |
|---|---|---|
| `Labels/Arbitrate` | ~19.0s | **49%** |
| `Labels/Curved/Collect` | ~13.9s | **36%** |
| `Labels/PointDraw` | ~2.0s | 5% |
| `Labels/Point/Build` | ~1.7s | 4% |
| everything else (all tile work, sort, cull, etc.) | ~2.1s | 6% |

**`Labels/Arbitrate` + `Labels/Curved/Collect` = 85% of all UI-thread time.** Tile
rendering/parsing/rasterization is irrelevant to responsiveness - it's ~8-12s per window but
100% background thread (`Tile/Upload`, the only UI-thread tile cost, totals 446ms across the
whole trace).

This was NOT the original hypothesis (rebuild *count* being the dominant cost) - the
instrumentation disproved that: it's rebuild count x rebuild cost, where cost grows with the
candidate set, concentrated in two specific functions.

## Why: candidate set grows every rebuild, and rebuilds happen ~40 times

Every tile-render completion re-publishes `ActiveTileLabels`, which triggers a full
`LabelModule.Rebuild()` (150ms debounce does nothing here since tiles land every 600-1900ms,
well past it). Per-rebuild cost scales with the CURRENT tile-set size, which only grows during
load:

| Window | rebuilds | tiles/rebuild | curved inst/rebuild | Arbitrate avg | Collect avg |
|---|---|---|---|---|---|
| 1 | 6 | 3 | 76 | 71ms | 86ms |
| 2 | 7 | 12 | 250 | 289ms | 141ms |
| 3 | 5 | 20 | 403 | 511ms | 306ms |
| 5 | 4 | 29 | 685 | 703ms | 458ms |
| 7 | 3 | 39 | 1018 | 793ms | 579ms |
| 9 | 3 | 51 | 1267 | 1001ms | 594ms |

Arbitration scales ~linearly at **~0.8-1.0ms per curved instance** (~8 collision boxes each,
so ~0.1ms/box - not itself pathological, see "secondary fix" below). Steady-state candidate
count is ~1267 curved instances; **~40 rebuilds processed 24,688 curved instances cumulatively
- roughly 20x redundant work**, all because each of those 40 rebuilds re-did arbitration and
arc-walking from scratch for a tile set that had mostly already been arbitrated in the previous
rebuild.

## The waste compounds - most of the work is thrown away

- **~88% of curved candidates lose arbitration**: ~1139 candidates/rebuild -> ~139 accepted.
  Repeat-anchor instances (up to 8/part) collide with each other via `MinRepeatDistance` and
  get rejected.
- **~92% of arc-walked glyphs are discarded**: ~10,500 glyphs walked/rebuild -> ~860 actually
  drawn (`GlyphsCand` vs `Visible.GlyphCmds`).
- **`Labels.Culled` is nearly zero** (0-158 total across the whole trace) - draw-margin culling
  does almost nothing, because arbitration already rejected almost everything off-screen before
  culling ever runs. The overscan's cost is paid entirely in Collect+Arbitrate, not recovered at
  cull time.

## Ranked fix plan

### 1. Coalesce rebuilds during bulk tile loading - the primary fix, do this first

Tiles land every ~600-1900ms (2 concurrent renders, each 1-2s+). Every landing re-publishes
`ActiveTileLabels` and triggers a full rebuild via the existing 150ms debounce, which does
nothing to prevent this since 150ms of *quiet* never happens during a bulk load.

**Plan**: suppress label rebuilds while `RendererModule._renderQueue`/`_pending` indicates tiles
are actively streaming in, with a periodic "show something" rebuild (e.g. every ~2s) so the view
doesn't look dead during a long load. Exact mechanism TBD at implementation time - options:
- RendererModule exposes a "tiles in flight" signal (queue+pending non-empty) that LabelModule's
  debounce timer checks/extends against, instead of a flat 150ms.
- Or: LabelModule tracks its own "time since last rebuild" and enforces a minimum interval
  (e.g. 500ms-1s) between rebuilds regardless of how often `ActiveTileLabels` republishes,
  separate from the existing "quiet for 150ms" debounce (which stays for the pan case).

**Estimated impact**: ~40 rebuilds -> ~5-10, i.e. roughly **38s -> 5-10s of UI work**. This alone
should mostly fix the reported freeze. Re-measure with the same instrumentation before deciding
whether fixes 2-5 below are still worth doing.

### 2. Reduce overscan, or arbitrate a smaller set

`RendererModule.OverscanFraction=0.5` on a 768x1280 1:1 viewport means the loaded/arbitrated area
is **~3.2x the viewport** (1536x2048 before 256px tile-grid snapping adds more). This multiplier
lands directly on both `Arbitrate` and `Curved/Collect`. Dropping to e.g. 0.25 would roughly
halve both.

**Coupling constraint**: `LabelModule.DrawMarginFraction` MUST stay equal to
`RendererModule.OverscanFraction` (already documented at both definition sites) - lowering one
without the other reintroduces the "pan a little and it rebuilds" bug fixed earlier this
project. Lowering the overscan shortens the no-rebuild pan budget as a real tradeoff, not just
an implementation detail.

**Do after #1 and re-measurement** - may turn out unnecessary if coalescing alone is enough.

### 3. Cheaper arbitration (secondary, only if still hot after #1/#2)

~0.1ms per collision-box hit-test in `CollisionIndex` is worth profiling directly - with 64px
grid cells and ~8 boxes/instance in dense areas, many entries can land in one cell
(`CollectCandidates`'s per-cell bucket walk). Not attempted yet; only pursue if #1+#2 don't bring
`Arbitrate` down enough on their own.

### 4. Dilated halo mask instead of N-offset-copies (background thread, not a freeze fix)

`Labels.CurvedRaster.Blits` ~4300/rebuild for ~860 visible glyphs - **~80% of blit volume is
halo** (`HaloCopies=4` copies + 1 fill = 5x per glyph). `PHONE-TEXT-RASTER-PLAN.md`'s Stage 2
already documents the fix (one dilated alpha mask cached alongside the fill mask, one blit
instead of N). This doesn't touch the UI thread (LabelSurface rasterization is already
background), so it's NOT a freeze fix - it's a `LabelSurface.Rebuild` latency fix (~900ms ->
~300ms per rebuild's background pass), which matters for how quickly curved labels visually
settle after a rebuild, not for input responsiveness.

### 5. Cache decoded sprites across tile renders (minor, occasional multi-second spike)

`Tile/Raster/Pattern` showed one call at `max=1950ms` (window 1) and another at `max=554ms`
(window 6) - `TileRenderer.RenderCore`'s `sprites` dictionary is allocated fresh PER TILE RENDER
CALL (`var sprites = new Dictionary<string, SpriteImage>();` at the top of `RenderCore`), so
every newly-encountered sprite gets a fresh PNG decode on every tile that uses it, not just once
ever. Background thread, so not a freeze cause, but a real, fixable multi-second spike source.
Fix: hoist sprite decoding to a cache that outlives one `Render()` call (e.g. owned by
`RendererModule`, passed into `TileRenderer.Render`, or a new small platform-level cache
keyed by sprite path).

## Explicitly considered and deprioritized: moving point labels (XAML TextBlock) to DirectWrite

Asked and analyzed 2026-08-31. Point labels (house numbers/building/city names) still render via
XAML `TextBlock` (Segoe UI, wrong font vs. the real bundled faces) while curved labels moved to
`LabelSurface`/DirectWrite this session (see `PHONE-TEXT-RASTER-PLAN.md`).

**Perf case is weak**: only `Labels/PointDraw` (~2.0s, 5% of UI time) would move to a background
thread; `Labels/Point/Build` (~1.7s, 4%) is placement/wrap/collision-quad math, not TextBlock
construction, and would NOT be removed by switching the draw backend.
`Labels/TextBlockMeasure` (~0.36s) would swap cost, not remove it (DirectWrite's own measure
call is comparable, ~0.65ms vs TextBlock's ~0.9ms). Net UI-thread saving: **~2s of 38.7s** - it
does not touch the 85% (`Arbitrate`+`Curved/Collect`) that actually matters. It would also add
~55% more background blit volume (~2400 more commands/rebuild) on top of curved's ~4300, on a
background thread that's already running 20-30s of work per flush window - not free.

**Real, separate reasons it's still worth doing eventually**: (a) font correctness - point
labels are visibly the wrong typeface vs. the real style; (b) it would collapse two parallel
measurement systems (TextBlock-based for points, DirectWrite-based for curved) that currently
must differ, which was itself the root cause of an earlier curved-label spacing bug, and would
let LabelSurface + LabelModule's positioning collapse back to one surface/one transform instead
of two independently-tracked ones (`_pointLabelsCanvas` + `_labelSurface.Visual` - see
`LabelModule.RepositionOverlaysNow`'s doc comment for why they're currently split).

**Decision: defer.** Do fix #1 (rebuild coalescing) first and re-measure - `PointDraw`'s 2.0s
becomes a much larger fraction of a much smaller total after that, which may change the calculus
later. Revisit after #1's re-measurement, not before.

## Verification plan for fix #1 (and any of #2-5 that follow)

Re-run the same real-device load with `PerfFlusher` active, compare against this document's
baseline numbers directly:
- `Labels.Rebuild` count across the load (currently ~40 cumulative across all windows)
- Sum of `Labels/Arbitrate` + `Labels/Curved/Collect` UI-thread time (currently ~32.9s)
- Peak/steady-state UI-thread busy % per flush window (currently climbs to 89-95%)
- Subjective: does the initial view still feel frozen for ~25s

If #1 alone doesn't bring UI-thread busy% down to a reasonable range (rough target: well under
50% sustained, no multi-second unresponsive stretches), proceed to #2 with the SAME
before/after measurement discipline before touching #3-5.

## Update 2026-08-31: fix #1 (rebuild coalescing) implemented

`MapyCzWpClientRT/Modules/Labels/LabelModule.cs`: added a `MinRebuildIntervalMs=750` floor,
separate from and in addition to the existing 150ms quiet-debounce (`QuietDebounceMs`).
`RefreshLabels` now computes the debounce timer's next delay via `NextRebuildDelayMs()` instead
of a flat 150ms whenever a real rebuild is needed (signature changed or panned past budget):
`max(150ms, MinRebuildIntervalMs - elapsed-since-last-real-Rebuild())`. Recomputed on every
timer restart (every `ActiveTileLabels` publish), which converges on firing at a fixed instant
750ms after the previous rebuild STARTED, regardless of how many publishes land in between -
worked through in the code comment on `NextRebuildDelayMs`. `_lastRebuildTickCount` is stamped
at the very top of `Rebuild()` (start, not end, deliberately - see that stamp's comment).

First build / zoom-change path is unchanged (still rebuilds immediately, not subject to the
floor) - nothing should be dead-blank on first paint or after a zoom.

Not yet re-measured on real hardware with `PerfFlusher` - next step is exactly the verification
plan above: re-run the same load, compare `Labels.Rebuild` count, `Arbitrate`+`Curved/Collect`
sum, and peak UI busy% against this document's baseline numbers.

## Update 2026-08-31 (later): fix #1 measured ineffective, replaced with v2 (queue-idle gating)

Re-measured fix #1 (the flat 750ms floor) on real hardware (`lumia1020perflog3.txt`): **no
real improvement**. 39 rebuilds in ~55.8s vs. baseline's ~40 in ~53s - essentially identical.
`Arbitrate`+`Curved/Collect` summed to ~35.8s of UI time, same order as the ~32.9s baseline.

Root cause of the non-improvement: natural tile-completion spacing during a bulk load
(`MaxConcurrentRenders=2`, ~1-2s/tile) was already close to or above the 750ms floor, so it
rarely engaged - and even when it did, rebuilding less often just meant each remaining
rebuild hit a LARGER accumulated candidate set (it keeps growing for the whole load), so
total work stayed roughly conserved. A time-based floor can't win against a cost model where
every rebuild re-arbitrates the ENTIRE candidate set from scratch, every time.

**v2 (implemented, not yet re-measured)**: defer the real rebuild until RendererModule's tile
queue is actually IDLE for the current view, not just "quiet for a while":
- `ActiveTileLabels` gained `TilesInFlight` (`Core/Messages.cs`), set by
  `RendererModule.PublishActiveLabels` from `_pending.Count > 0 || _renderQueue.Count > 0`.
- `LabelModule.NextRebuildDelayMs(bool tilesInFlight)` replaces the flat-floor version: while
  tiles are in flight, defers up to `SafetyValveIntervalMs=5000` since the last real rebuild
  (a rare forced interim rebuild so a long load doesn't stay completely unlabeled); once tiles
  settle, collapses to the plain 150ms quiet-debounce and rebuilds promptly.
- Each label candidate should now get arbitrated ~once against its FINAL position in the
  tile set for one screen's worth of loading, instead of ~10-20 times on average as the set
  grew - the real reduction in total work fix #1 v1 didn't achieve.

Trade-off accepted (per user decision): the view can show 0 curved/point labels for however
long tiles keep streaming in without a 5s gap - acceptable given tile rendering itself is
already the dominant wall-clock cost on this hardware, and the safety valve caps how long that
can go on.

Not yet re-measured on real hardware - next step is the same verification plan, now against
these two real baselines (v1's ~39 rebuilds/~35.8s AND the original ~40/~32.9s).

## Update 2026-08-31 (final): fix #1 v2 confirmed effective on real device

Re-measured (`l1020perflog4.txt`), same 56-tile initial load (`Renderer.TilesQueued=56`,
`Tile.Rendered` sums to 56 in both this and the prior logs):

| Metric | Baseline | v1 (flat floor) | v2 (queue-idle) |
|---|---|---|---|
| `Labels.Rebuild` count | ~40 | ~39 | **7** |
| `Arbitrate`+`Curved/Collect` sum | ~32.9s | ~35.8s | **~6.1s** |
| UI-thread busy total | ~38.7s | ~41.5s | **~8.4s** |
| Total wall-clock (same tile set) | ~53s | ~55.8s | **~32.7s** |
| Peak UI busy% | 89-97% | 90-97% | **37%** |

Rebuild count and Arbitrate+Collect both fell ~5.4-5.7x, essentially matching each other -
confirms each label candidate now gets arbitrated roughly once against its near-final
candidate set (a handful of times per load) instead of ~10-20 times as the set grew. This is
the real fix v1's frequency floor couldn't deliver (see the "measured ineffective" update
above for why).

**Bonus, unanticipated**: total wall-clock also dropped ~40% (53s -> 32.7s) for the identical
56-tile load, even though raw `Tile/Render` background cost is basically unchanged (~54s of
work either way). Likely cause: with the UI thread no longer pegged at 90-97%, the background
tile-render thread pool had more actual CPU availability on this hardware - suppressing label
churn sped up tile loading itself as a side effect.

**Status: fix #1 done, confirmed effective, no further action planned here.** Next real
bottleneck (if pursued) is plain tile rendering itself - `Tile/Render (total)` is now ~54s of
raw work across the load, `Tile/Raster/Stroke` the single largest sub-bucket every window -
a separate, non-label investigation (TileRenderer's stroke rasterization), not covered by
this document (see `PHONE-GPU-RENDERER-PLAN.md`).

## Update 2026-09-01: fix #6 identified - incremental label-surface blit (not started)

User question: during a pure pan (no rebuild), does the label layer just move the existing
bitmap instead of re-rendering text? **Yes, already true** - `LabelModule.RepositionOverlaysNow`
translates both the point-label canvas and the curved-label bitmap via `RenderTransform` on
every pan tick; nothing gets re-rasterized until an actual `Rebuild()` fires. That part is
solved.

What's NOT solved: when `Rebuild()` *does* fire (new tiles crossed the coalescing threshold),
it currently regenerates the ENTIRE label surface from scratch, every time - confirmed in code:

- `Rebuild` sizes ONE monolithic buffer to the whole overscanned viewport
  (`surfaceWidth = ViewportWidth + 2*drawMargin`, `LabelModule.cs` ~679-682), not a grid of
  per-tile chunks.
- `LabelSurface.Rebuild`/`UploadToUi` allocates a **fresh** `WriteableBitmap(width, height)`
  every call (`LabelSurface.cs` ~178) - the previous rebuild's buffer is discarded, not reused
  or incrementally updated.
- Every accepted candidate's glyph-draw commands get re-blitted into this fresh buffer every
  rebuild, even glyphs whose position/content is IDENTICAL to the previous rebuild.

Real cost evidence: `Labels/CurvedRaster/Blit` runs 600-900ms per rebuild window even though
the glyph ATLAS underneath it already has a high hit rate (`Labels.Atlas.Hit` vastly
outnumbers `Labels.Atlas.Miss` in every real log) - i.e. individual glyph *rasterization* is
already cached and cheap; the cost that remains is re-*compositing* (blitting) every visible
glyph into a brand-new buffer on every single rebuild, arbitration result unchanged or not.

**Important constraint, ruled out one naive fix**: label collision arbitration
(`CollisionIndex`) is inherently whole-viewport, not per-tile - a label's box can span a tile
boundary, curved labels get assembled across tiles (`LineAssembler`), and a brand-new
candidate in one tile can legitimately bump an already-placed label in a *different, unchanged*
tile out of the winning set. So "cache/skip whole tiles the way `RendererModule` caches pixel
tiles" does NOT work directly for the arbitration step - the winning set can shift globally on
any rebuild. (Arbitration itself is cheap per the perf logs - hundreds of ms, not the
bottleneck - so this isn't asking to make arbitration itself incremental, only the
blit/composite step downstream of it.)

**Two candidate directions, not yet chosen between - needs its own investigation pass before
implementation:**

1. **Diff-and-patch the existing monolithic buffer.** Keep one surface, but instead of a fresh
   `WriteableBitmap` every rebuild: (a) keep the previous rebuild's pixel buffer alive, (b) diff
   the new accepted-candidate list against the previous rebuild's by a stable per-candidate key
   (text + anchor + style, or similar), (c) for glyphs unchanged since last rebuild, skip
   re-blitting - reuse whatever's already in the buffer at the right location; (d) since the
   buffer's world-anchor (`bufferOriginX`/`worldOriginX`) generally shifts every rebuild (the
   view panned), unchanged content needs a bulk pixel-shift (memcpy/`Array.Copy` per row into
   the new buffer at the new offset) before new-only glyphs get blitted on top. Real complexity
   here is that shift step - it's very similar to what `RendererModule`'s tile-grid already
   gets "for free" from being tile-aligned, and a non-tile-aligned monolithic buffer doesn't
   have that.
2. **Give the label layer its own tile-aligned grid, mirroring `RendererModule`'s tile
   cache - but only for compositing, not for arbitration.** Keep arbitration exactly as-is
   (whole-viewport, cheap, unchanged), but after arbitration decides the winning candidates,
   bucket the resulting glyph-draw commands by which fixed-size grid cell (not necessarily
   256x256 - could match `RendererModule`'s tile grid, or use its own coarser grid sized for
   typical label density) each command's glyph quad falls under. Maintain a small cache of
   already-rasterized per-cell bitmaps, keyed by a content hash of that cell's command list.
   Only cells whose content hash changed since the last rebuild get re-blitted; unchanged
   cells are just repositioned (same `RenderTransform` trick `RepositionOverlaysNow` already
   uses for the whole surface, applied per cell) or reused directly. Composing the final
   visual from N small `Image`/bitmap elements instead of one big one is architecturally
   closer to how `RendererModule` already works, which may make it easier to reason about, at
   the cost of managing N small surfaces instead of one (more moving parts, more XAML visual
   elements on screen at once - real cost on this hardware, per `RendererModule`'s own tile
   count).

**Open questions to resolve before implementation** (flagging rather than guessing): what a
stable per-candidate identity key should be (text+anchor+faceName+size is a reasonable start,
but curved labels also carry a `Polyline` that can itself change shape slightly between
rebuilds as more tiles arrive and `LineAssembler` re-merges fragments - would that count as
"changed"?); whether direction 2's grid should reuse `RendererModule.TileSize` exactly (label
density doesn't necessarily match a good grid size for glyph compositing) or use its own;
measuring whether the real cost is dominated by many-small-glyph blits (favors direction 1) or
by a few expensive curved/multi-line labels (favors direction 2, since those tend to cluster
geometrically and would hash-stabilize per cell more often).

**Status: written up 2026-09-01, not started.** Do after `PHONE-GPU-RENDERER-PLAN.md`'s
current work (Stage 3 threading, tile-render queue prioritization) settles, per user's own
ordering.
