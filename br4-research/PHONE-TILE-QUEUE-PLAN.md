# Phone tile-render queue: visible-first priority plan

Status: **Implemented 2026-09-01, builds clean, not yet verified on real hardware.** User asked
to pull this ahead of `PHONE-GPU-RENDERER-PLAN.md`'s Stage 3 rather than wait. Independent of
the CPU/GPU rasterization backend question - this is purely about the ORDER `RendererModule`
chooses to render queued tiles in, orthogonal to how each individual tile gets rasterized.

## Implementation, 2026-09-01

All in `MapyCzWpClientRT/Modules/Renderer/RendererModule.cs`, matching the design below exactly:
- `_renderQueue` (`Queue<Tuple<int,int,int,string>>`) replaced by `_visibleQueue`/
  `_overscanQueue` (`LinkedList<Tuple<int,int,int,string>>`) + `_queuedNodes`
  (`Dictionary<string, LinkedListNode<...>>`).
- `OnViewChangedCore` now also computes the strict (non-overscanned) visible tile rect
  (`strictStartTileX/Y`/`strictEndTileX/Y`) alongside the existing overscanned one, and
  classifies each visited tile with `isStrictlyVisible`.
- The per-tile enqueue branch now checks `_queuedNodes` first: not queued -> `EnqueueRender`
  into the matching tier; queued in the wrong tier -> move the node to the back of the correct
  tier (upgrade/downgrade, append-to-back per user's decision); queued in the right tier ->
  untouched; not in `_queuedNodes` but in `_pending` -> already actively rendering, left alone.
- Pruning added right after the tile-visit loop: `_queuedNodes.Keys.Except(visible)` (same
  pattern `_activeTiles`' own eviction already used) removes the node from whichever tier list
  holds it, from `_queuedNodes`, and from `_pending` - confirmed this can never touch an
  in-flight render since `PumpRenderQueue` removes a node from `_queuedNodes` the instant it's
  dequeued to start.
- `PumpRenderQueue` now does `_visibleQueue.First ?? _overscanQueue.First` - visible always
  drains first, overscan only when visible is empty.
- `PublishActiveLabels`'s `tilesInFlight` simplified to `_pending.Count > 0` alone (the doc's
  own reasoning for why that's sufficient, confirmed correct - pruning clears `_pending`
  together with the queue node so there's no phantom-entry risk).
- A side effect not originally planned but correct: a queued tile from a stale zoom level
  (user zoomed before it was dequeued) is now automatically pruned too, since its key encodes
  the old zoom and won't appear in the new `visible` set - previously such a tile silently kept
  rendering to no purpose.

Builds clean (`MSBuild MapyCzWpClientRT.csproj`, ARM/Debug) - compiled to
`MapyCzWpClientRT.exe` with zero errors; the only error in that run is a pre-existing AppX
packaging-target issue (`TargetPlatformMinVersion` comparison, MSB4086) unrelated to this
change and present in this dev environment regardless.

User confirmed working on the real Lumia 1020, then reported a follow-on symptom: panning
while overscan tiles rendered in the background dropped to ~2-3fps. Root cause: dual-core
hardware, and `MaxConcurrentRenders=2` means two CPU-bound render threads (200-800ms each) can
saturate both cores at once, leaving nothing for the UI thread to composite/handle input with.
Acceptable while NEWLY VISIBLE tiles are queued (worth it, short burst, get them on screen
fast) but not for the potentially-long tail where only background overscan tiles are left.

## Update 2026-09-01: tiered render concurrency (implemented)

Per user's own suggested fix. Added `MaxConcurrentOverscanRenders = 1` alongside the existing
`MaxConcurrentRenders = 2`. `PumpRenderQueue` now: if the visible tier has anything queued, use
the full `MaxConcurrentRenders` cap as before (regardless of what's currently running); once
the visible tier is empty and only overscan tiles remain, throttle to
`MaxConcurrentOverscanRenders` instead - i.e. don't start a second overscan-tier render while
one is already active, freeing one core back to the UI thread. As soon as a new tile becomes
visible (next `OnViewChangedCore` call), the loop sees the visible tier non-empty again and
happily uses the freed second slot for it - no separate "is one of the active renders visible
or overscan" bookkeeping needed, since the visible tier being non-empty is itself sufficient to
justify the higher cap. Builds clean, same as above. **Not yet re-verified on real hardware.**

## Symptom (user report)

Tiles visibly render in something like a left-to-right column scan, not by importance: at any
given moment during initial load, tiles in the OVERSCAN margin on the left/right edges (already
scrolled out of view, or never strictly visible at all) can finish rendering before tiles at the
TOP/BOTTOM of the actual visible screen - the ones the user is actually looking at a blank hole
for.

## Root cause, confirmed in code

`RendererModule.OnViewChangedCore` (`RendererModule.cs` ~155-260) computes ONE combined
rectangle - `startTileX..endTileX` / `startTileY..endTileY` - that already has the overscan
margin baked into its bounds (`overscan = min(ViewportWidth,ViewportHeight) * OverscanFraction`,
added/subtracted before the floor/tile-index conversion). There is no separate "strict visible"
vs "overscan" distinction anywhere - every tile inside that one combined rectangle is enqueued
via `EnqueueRender` in the same nested loop, in plain row-major order (`x` outer, `y` inner,
increasing).

For a 16:9 phone screen with a symmetric overscan margin, that row-major scan means: the entire
leftmost column - including its overscan-only rows above/below the actual visible band - gets
queued and rendered (up to `MaxConcurrentRenders=2` at a time) BEFORE the second column even
starts, regardless of whether any of that leftmost column is still on-screen by the time its
turn comes. That's the "spiral"/scan-line look the user is seeing, and it's a real scheduling
problem, not a rendering-speed problem - `PHONE-GPU-RENDERER-PLAN.md`'s work makes each tile
faster, but doesn't change the ORDER they complete in.

`EnqueueRender`/`PumpRenderQueue`/`_renderQueue` (`RendererModule.cs` ~309-322) is a single
plain `Queue<Tuple<int,int,int,string>>` - strict FIFO, no priority, and (today) nothing ever
removes an already-queued entry once added, even if that tile scrolls completely out of the
loaded rect before its turn comes - a real second waste this plan also fixes (see "Pruning"
below), found while designing this, not originally reported.

## Design

### Two-tier queue instead of one FIFO

Replace `_renderQueue` (`Queue<Tuple<int,int,int,string>>`) with two ordered collections - a
**visible tier** and an **overscan tier** - each needing three operations a plain `Queue<T>`
can't do:

- Enqueue at the back (same as today).
- Dequeue from the front (same as today).
- **Remove an arbitrary already-queued entry by key** - needed both to move a tile between
  tiers (upgrade/downgrade, below) and to prune a tile that's left the loaded rect entirely
  (below). `Queue<T>` has no such operation; `LinkedList<Tuple<int,int,int,string>>` does
  (`O(1)` removal given the node reference), same choice `TileMapControl`/`RendererModule`'s
  existing dictionary-of-visuals pattern already leans on for exactly this kind of
  add/reposition/remove-by-key bookkeeping.

Concretely: `LinkedList<Tuple<int,int,int,string>> _visibleQueue`, `LinkedList<...>
_overscanQueue`, plus `Dictionary<string, LinkedListNode<Tuple<int,int,int,string>>>
_queuedNodes` (key -> node, regardless of which list it's currently in) for `O(1)` lookup
without scanning either list. `_pending` (the existing `HashSet<string>`) stays as-is -
unchanged meaning ("queued OR actively rendering"), still gates duplicate `EnqueueRender` calls
the same way it does today.

### Classifying a tile: visible vs. overscan-only

`OnViewChangedCore` already computes the combined (overscanned) tile-index rectangle. It needs
to ALSO compute the STRICT visible rectangle (the same `startX`/`startY`/`ViewportWidth`/
`ViewportHeight` math, without adding/subtracting `overscan`) so each tile visited in the
existing combined loop can be classified:

```
isStrictlyVisible = tileX in [strictStartTileX, strictEndTileX] AND tileY in [strictStartTileY, strictEndTileY]
```//pseudocode, not real syntax - the real strict bounds are the same floor/tile-index
conversion already used for the overscanned bounds, just without the `overscan` term.

### Enqueue / upgrade / downgrade, per tile visited in the existing loop

For each tile key the existing combined loop visits that still needs a real render (same gate
as today: not in `_renderCache`, not in `_pending`, not in `_knownEmpty`):

- **Not currently queued** (`key` not in `_queuedNodes`): enqueue at the back of whichever tier
  matches `isStrictlyVisible` right now - this is the common case, unchanged in spirit from
  today's `EnqueueRender`, just tier-aware.
- **Already queued, tier matches current classification**: leave it exactly where it is - do
  NOT touch its queue position. (Re-appending every unchanged tile on every `OnViewChanged`
  call would be wasteful and would also reorder tiles that don't need reordering, undermining
  the whole point.)
- **Already queued in the overscan tier, now strictly visible** (upgrade): remove its node
  from `_overscanQueue`, append a fresh node to the BACK of `_visibleQueue`. Per user decision:
  append to the end, not jump to the front - stays behind other already-queued visible tiles,
  ahead of all overscan tiles. Simpler, avoids reorder thrash from repeated back-and-forth
  panning.
- **Already queued in the visible tier, now overscan-only** (downgrade): remove its node from
  `_visibleQueue`, append to the back of `_overscanQueue`. Symmetric with the upgrade case.

### Pruning: drop queued tiles that left the loaded rect entirely

Per user decision: overscan tiles get NO anti-starvation guarantee (no age-based promotion) -
if the visible queue keeps being fed by continuous panning, overscan tiles simply wait, which
is fine since overscan is a smoothness/margin nicety, not something on-screen yet. But the
FLIP side of "no guarantee" is real waste today: a queued-but-not-yet-started tile that scrolls
completely out of even the overscan margin before its turn comes is currently rendered anyway
(nothing ever cancels a queued entry). Per user's explicit follow-up: **prune it instead.**

After the existing combined loop finishes (it already computes the full "still relevant" key
set implicitly by visiting every tile in the current overscanned rect), diff `_queuedNodes`'
keys against that set - same `Except()` pattern `OnViewChangedCore` already uses to remove
stale `_activeTiles` visuals (`_activeTiles.Keys.Except(visible).ToList()`). For every queued
key NOT in the current relevant set: remove its node from whichever list holds it, remove it
from `_queuedNodes`, and remove it from `_pending` too (safe - being present in `_queuedNodes`
at all means it hasn't been dequeued/started yet; an ACTIVELY RENDERING tile was already
removed from `_queuedNodes` at the moment `PumpRenderQueue` dequeued it to start the render, so
pruning can never touch an in-flight render - nothing to cancel, nothing racing).

### Pumping: visible tier drains first, always

`PumpRenderQueue` (`RendererModule.cs` ~313-322) changes from "dequeue `_renderQueue`" to:
while a render slot is free (`_activeRenderCount < MaxConcurrentRenders`), dequeue from the
FRONT of `_visibleQueue` if it's non-empty; only dequeue from `_overscanQueue` if
`_visibleQueue` is empty. Each successful dequeue also removes that key from `_queuedNodes`
(it's no longer "queued", it's "active" - `_pending` already covers that state, unchanged).

### What doesn't change

- `_pending`'s meaning and lifecycle (added at enqueue, removed at completion) - unchanged.
- `MaxConcurrentRenders` and the render-slot accounting in `PumpRenderQueue` - unchanged.
- `RenderTileAsync`, `DisplayTile`, the render-cache/fallback-synthesis logic - none of this
  cares which tier a tile came from, only that it got dequeued and rendered.
- `PublishActiveLabels`'s `TilesInFlight` check (`_pending.Count > 0 || _renderQueue.Count >
  0`, `RendererModule.cs` ~294) - needs updating to check `_pending.Count > 0` (which alone
  should already be a correct, sufficient signal post-refactor - `_pending` is added-to at the
  same moment either queue gains an entry and removed-from only on real completion, same
  invariant as today) or, if kept explicit for clarity, `_pending.Count > 0 ||
  _visibleQueue.Count > 0 || _overscanQueue.Count > 0`. Worth double-checking this invariant
  actually holds once pruning can remove a `_pending` entry WITHOUT that tile ever completing -
  confirm `_pending.Remove(key)` happens in the prune path (it must, see above) so a pruned
  tile doesn't leave `_pending` permanently stuck with a phantom entry.

## Open question for whoever implements this (flagging, not guessing)

Whether a currently-ACTIVELY-RENDERING tile whose result is about to land (via
`RenderTileAsync`'s completion callback) needs any special handling if the tile has, by then,
scrolled out of the loaded rect entirely (i.e. it would have been pruned had it still been
merely queued). Today's existing code already handles a similar case for cache/display purposes
- worth confirming during implementation that the completion path still does the right thing
(cache the result if it's real content, but don't force it onto `_canvas` if it's no longer in
`_activeTiles`'/`visible`'s current set) rather than assuming this plan's queue changes need to
touch that path too. Likely no change needed there, but not yet verified against the real
completion-callback code.

## Verification plan

- Real-device visual check during an initial load / fast pan: tiles across the TOP and BOTTOM
  of the visible screen should finish before far-off-screen overscan tiles on the LEFT/RIGHT
  edges, reversing today's observed left-to-right-column scan order.
- `PerfCounters`/log check: no change expected to `Tile/Render (total)`'s sum (same tiles,
  same cost per tile) - this plan changes ORDER, not volume of work, except for the pruning
  fix, which should show up as a measurable DROP in `Renderer.TilesQueued`/`Tile.Rendered`
  relative to before (fewer tiles rendered that immediately scroll back out) on a real
  continuous-panning session.
- Confirm `_pending` never leaks a phantom entry after a prune (a tile that's pruned then
  later re-enters the loaded rect should be enqueueable again, not silently blocked forever by
  a stale `_pending` entry that was never cleared).
