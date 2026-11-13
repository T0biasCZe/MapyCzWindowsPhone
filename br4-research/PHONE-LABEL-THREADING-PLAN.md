# Phone label rebuild: move arbitration off the UI thread

Status: **Stages 1-4 implemented 2026-09-01, build clean, not yet verified on real hardware.**
Follows on from `PHONE-LABEL-PERF-PLAN.md` (whose fix #1 cut the rebuild COUNT ~5.7x but not
the cost of each one) and from the tile-queue work in `PHONE-TILE-QUEUE-PLAN.md` (whose
follow-on concurrency fix helped the reported pan lag "a little bit" - because it was treating
CPU contention, which turned out not to be the real cause).

## Implementation progress, 2026-09-01

**Stage 1 (glyph/font thread-safety) - done.** `DirectWriteGlyphRasterizer`: added
`PreloadFaces()` (resolves every bundled face + the fallback face synchronously, once), called
from `LabelModule.Initialize` right after construction - makes `_faces` read-only in normal
operation afterwards, so no lock needed there. Added a lock (`_faceRasterLock`) around
`_loggedSubstitutions.Add` (the one real remaining concurrent-mutation path - an unrecognized
face name reachable from both the UI thread and LabelSurface's background pass) and, as cheap
defense-in-depth, around the now-normally-dead `_faces` write path too (double-checked inside
the lock). `GlyphAtlas`: added a lock around `_cache` reads/writes - turned out this could
*already* race today even before any of this plan's work, since `LabelSurface.Rebuild` doesn't
cancel a superseded background rasterization pass, only discards its result at commit time, so
two rebuilds started close together can have two threads calling `Get` concurrently. Builds
clean (MSBuild, ARM/Debug, zero compile errors - see the tile-queue plan doc for the one
pre-existing unrelated AppX-packaging error present in this dev environment regardless).

**Stage 2 (behaviour-preserving split) - done.** `LabelModule.Rebuild` split into
`PrepareOnUi` (view read, point-label `TextBlock` measurement, curved-chain assembly - the
genuinely UI-bound + cheap work) -> `ResolveCore` (curved collection, config-hash, sort/reuse,
arbitration, cull+emit - the ~1450ms pure phase) -> `CommitOnUi` (`_built*` state, kicks off
`LabelSurface.Rebuild`'s existing background rasterization, starts the chunked point draw),
connected by two small data-holder classes (`RebuildInput`, `RebuildOutput`). Still called
fully synchronously inline (`Rebuild()` is now just `PrepareOnUi -> ResolveCore -> CommitOnUi`
back to back) - **no threading change yet**, so this is verifiable as visually/behaviourally
identical before Stage 3/4 touch anything risky. One deliberate change folded in now rather
than deferred to Stage 4: `_built*` state (`_builtStartX/Y`, `_builtZoom`, `_builtSignature`,
`_hasBuilt`) now commits at the END of the rebuild (`CommitOnUi`) instead of the start, matching
what Stage 4's async handoff will require (a superseded/failed background pass must never claim
`_builtSignature` for a build that never landed) - safe to do now specifically because nothing
reads those fields mid-`Rebuild()` in the still-synchronous call chain, so this has no
observable effect yet. Builds clean.

**Stage 3 (pre-warm + assertion) - done.** `PrepareOnUi` now, right after assembling curved
chains, calls `MeasureLineHeight(assembled)` + `MeasureTextWidth(assembled)` for every one -
the exact same calls (same char sequence, same face/size) `ResolveCore`'s
`CollectCurvedLabel`/`BuildCurvedInstance` will make later, so by the time they run it's a pure
cache hit. Added `_insideResolveCore` (set for the duration of `ResolveCore`, via try/finally
around a new `ResolveCoreImpl`) plus `Debug.Assert(!_insideResolveCore, ...)` at the top of
both `Measure`'s and `MeasureChar`'s cache-miss paths (the only two places that touch a real
`TextBlock`) - fires immediately in a Debug build if the pre-warm pass ever misses a case.
Debug-only by design (`Debug.Assert` no-ops in Release) - a development checkpoint, not a
runtime guard.

**Stage 4 (actual backgrounding) - done.** `Rebuild()` is now the single gated entry point:
`PrepareOnUi` still runs inline (UI thread), then either starts `ResolveCore` on
`_context.Background.Run` (mirroring `LabelSurface.Rebuild`'s own existing shape) or, if a
pass is already in flight, stashes the message in `_pendingRebuildMessage` and returns -
**single-in-flight discipline**, enforced by `_resolveInFlight`, is the one thing every bit of
`ResolveCore`'s unlocked shared-state access (`_collisionIndex`, `_prevAcceptedIds`,
`_prevConfigHash`, `_hasPrevAccepted`, `_curvedRejectedThisRebuild`) depends on for safety.
A `_resolveGeneration` counter (mirroring `LabelSurface._generation`) is kept as
belt-and-suspenders supersede protection alongside it, though the single-in-flight gate should
make it unreachable in practice. On completion (success or failure), the UI-thread callback
clears `_resolveInFlight`, commits (or discards, if superseded) via `CommitOnUi`, then re-enters
`Rebuild` with `_pendingRebuildMessage` if one arrived meanwhile. The six `PerfCounters.Time`
tags inside `ResolveCoreImpl` (`Curved/Collect`, `ConfigHash`, `Reuse`, `Sort`, `Arbitrate`,
`CullAndEmit`) were flipped from `onUiThread: true` to `false` to keep the perf log honest about
where the work now actually runs. Builds clean.

**Not yet done: Stage 5 (real-device re-measurement).** All five stages' code is now in place;
what remains is flashing it and confirming (a) the UI-thread-busy% drop this plan exists to
produce, and (b) no flicker regression in the anti-flicker machinery, which is the part most
exposed by committing on a delay now - see this doc's own Verification plan below.

## Motivation: measured, not assumed

User report: panning while tiles render in the background runs at ~2-3fps. From the worst
window of `MapyCzWpClientRT/L1020PERLOG7.TXT` (real Lumia 1020):

```
===== PERF window=5957ms  UI-thread busy=3260ms(55%)  background busy=12460ms =====
  Labels/Arbitrate        2015ms  n=2   avg=1007.7ms  max=1133ms
  Labels/Curved/Collect    823ms  n=2   avg=411.7ms
  Labels/Point/Build       150ms  n=2   avg=75.2ms
  Labels/TextBlockMeasure   79ms  n=173
  Labels/PointDraw          68ms  n=9
  Labels/Sort               31ms  n=2
  Labels/Curved/Assemble    12ms  n=2
  Labels/CullAndEmit         8ms  n=2
  Labels/ConfigHash          3ms  n=2
  Tile/Upload               10ms  n=12   <- the ENTIRE renderer's UI-thread cost
```

Summing the `Labels/*` UI buckets gives ~3190ms of the 3260ms UI-busy: **~98% of all UI-thread
time in that window is label rebuild**, at ~1.6s per rebuild, two of them in six seconds.
Tile rendering contributes 10ms and is already correctly backgrounded - it is not the problem
and never was.

The rebuild fires on the `SafetyValveIntervalMs = 5000` fallback path while tiles stream, so
during a pan into new area the UI thread locks solid for ~1.6s every ~5s. That is the reported
symptom exactly.

## What genuinely requires the UI thread (verified in code)

Only two things, both cheap:

1. **XAML `TextBlock.Measure()`** - `LabelModule.Measure` (line ~1056) and `MeasureChar`
   (~1323) each construct a `TextBlock` and call `.Measure()`. XAML objects have hard thread
   affinity on WinRT; this cannot move. **Cost: `Labels/TextBlockMeasure` = 79ms / n=173**, and
   it is already cached in `_measureCache` / `_charWidthCache` / `_lineHeightCache`, so the
   miss count decays toward zero as a session warms.
2. **Point-label drawing** - `BeginIncrementalDraw`/`Draw` construct real `TextBlock` elements
   into `_pointLabelsCanvas`. Also unavoidable, **already chunked** across
   `DrawBudgetMsPerTick = 8` ticks, and only 68ms measured.

Together: **~150ms of the ~1600ms.**

## What is on the UI thread for no technical reason

| Bucket | avg/rebuild | Why it can move |
|---|---|---|
| `Labels/Arbitrate` | **1008ms** | Loop of `_collisionIndex.TryPlace(p.Collidable)`. `CollisionIndex` is in `MapRender.Shared` - plain `Dictionary`/`List`/`HashSet`, pure geometry, zero platform dependency. |
| `Labels/Curved/Collect` | **412ms** | Arc walking + per-glyph placement (`Labels.Curved.GlyphsCand=21122` in that window). Pure `double` math over `DPoint`/`CollisionQuad`. |
| `Labels/Sort` | 16ms | `List.Sort` over ids and packed ints. |
| `Labels/Curved/Assemble` | 6ms | `LineAssembler`, also `MapRender.Shared`, portable. |
| `Labels/CullAndEmit` | 4ms | Rectangle intersection (`IntersectsViewport`). |
| `Labels/ConfigHash` | 1.5ms | FNV fold. |

**~1450ms with no UI-thread requirement.**

Decisive supporting evidence that the curved path is not XAML-bound: `LabelSurface.Rebuild`
(`LabelSurface.cs:99`) already calls `atlas.Get(...)` - which rasterizes cold glyphs through
DirectWrite - **from a background thread**, and has done since the curved-text work. The
`onUiThread: true` tag on `Labels/Curved/MeasureAdvance` documents where it is called from
today, not a constraint.

### Why it ended up this way

History, not design. The module was ported from the desktop WPF `MainWindow.xaml.cs`, where
the whole rebuild ran inline on the UI thread. When curved labels were reworked
(`PHONE-TEXT-RASTER-PLAN.md`), the **rasterization** half moved to the background - the class
doc comment states the intent, "the UI thread's only cost per curved rebuild is one pixel
upload" - but the **arbitration/collection** half feeding it was left in place. The
optimization stopped halfway.

## The one real obstacle: measurement ordering

`Rebuild()` cannot simply be wrapped in a `Task.Run`, because UI-bound measurement is
interleaved *into* the middle of the pure work:

- `BuildPointPending` -> `WrapText` -> `MeasureChar` (TextBlock), then `Measure` (TextBlock),
  and the resulting `Size` determines the collision quad that arbitration then consumes.
- `CollectCurvedLabel` -> `MeasureLineHeight` -> `MeasureChar` (TextBlock) for the collision-box
  half-height, plus `MeasureAdvanceForCurved` -> `_atlas.MeasureAdvance` (DirectWrite).

**The resolution: measurement is a pure function of `(text|char, size, face)` and is already
fully cached.** So it can be *pre-warmed* on the UI thread before handoff, after which the
background phase performs dictionary reads only and touches neither XAML nor DirectWrite.

This is what makes the whole plan tractable, and it has a second payoff: it keeps DirectWrite
entirely out of the new background phase, sidestepping the hazard in the next section rather
than having to lock around it.

## Hazard found while planning: `DirectWriteGlyphRasterizer` is not thread-safe (pre-existing)

`DirectWriteGlyphRasterizer.ResolveFace` (`Platform/DirectWriteGlyphRasterizer.cs:145`)
mutates `_faces` and `_loggedSubstitutions`, and the `Factory` property lazily assigns
`_factory` - all unsynchronized. Both `Rasterize` and `MeasureAdvance` go through it.

**This can already race today, before any change from this plan:** `LabelSurface.Rebuild` calls
`atlas.Get()` -> `Rasterize()` -> `ResolveFace()` on a background thread, while the UI thread
can be inside `MeasureAdvance()` -> `ResolveFace()` for the next rebuild. Concurrent
unsynchronized `Dictionary` mutation can corrupt the table or throw. `GlyphAtlas._cache`
(`MapRender.Shared/Text/GlyphAtlas.cs:20`) is likewise a plain `Dictionary` written from the
background pass.

Flagging this as a **hypothesis, not a conclusion**: this is a plausible source of the
unexplained `AggregateException` first-chance notices that have appeared across several device
logs and were deprioritized earlier. It has not been confirmed, and should not be treated as
diagnosed until it is.

Either way it is a real latent bug that this refactor's longer background window would make
more likely, so it is Stage 1 below.

## Staged implementation

Deliberately mirrors `PHONE-GPU-RENDERER-PLAN.md`'s proven shape - build the seam first as a
behaviour-preserving refactor, verify it on device, *then* change threads - because that
staging worked well on the GPU conversion and each stage stays independently shippable.

### Stage 1 - make the glyph/font layer thread-safe (independent, do first)

Smallest, riskiest-to-omit piece. Either:
- **(a)** `lock` inside `ResolveFace` and `GlyphAtlas.Get`, or
- **(b)** resolve every bundled face once in `Initialize` (the `FaceFiles` table is a fixed,
  known set) so `_faces` is read-only afterwards, plus a lock on `GlyphAtlas._cache`.

Prefer (b) for the faces (removes the mutation entirely on the hot path) plus a lock on the
atlas cache. Verify on device that the `AggregateException` noise does or does not change -
that is a free data point on the hypothesis above, either way.

### Stage 2 - split `Rebuild()` into explicit phases, still fully synchronous

Pure refactor, **no threading change**, so it can be verified as visually identical on device
before anything risky happens. Extract three methods with an explicit data object carrying
state between them:

- `PrepareOnUi(message, view)` -> builds point `Pending`s, assembles curved chains, returns a
  `RebuildInput`
- `ResolveCore(RebuildInput)` -> collect curved, config hash, sort/reuse, arbitrate, cull and
  emit; returns a `RebuildOutput` (`visiblePoints`, `glyphCommands`, `acceptedIds`,
  `configHash`)
- `CommitOnUi(RebuildOutput)` -> `_labelSurface.Rebuild(...)` + `BeginIncrementalDraw(...)` +
  the `_prev*`/`_built*` state writes

Verification for this stage is simply "labels look and behave exactly as before."

### Stage 3 - add the pre-warm pass

In `PrepareOnUi`, after assembling chains, warm every cache `ResolveCore` will need:
- per assembled chain: `MeasureTextWidth(label)` (fills `_curvedCharWidthCache` /
  `_curvedPairAdvanceCache`) and `MeasureLineHeight(label)` (fills `_lineHeightCache`)
- every distinct char of every curved label into `_charWidthCache`, so
  `MeasureCharForCurved`'s zero-advance fallback to `MeasureChar` can never reach a TextBlock
  from `ResolveCore`

Then add a debug-only guard proving the split is real: a counter incremented inside
`Measure`/`MeasureChar`/`MeasureAdvance` whenever they are called from `ResolveCore`. **It must
read zero.** Do not proceed to Stage 4 until it does - this is the assertion that the whole
plan rests on, and it is cheap to check.

### Stage 4 - actually move `ResolveCore` to a background thread

`_context.Background.Run(...)` around `ResolveCore`, marshaling back via `_context.Ui` to
`CommitOnUi`, same shape `LabelSurface.Rebuild` already uses.

Required discipline:

- **Single in-flight only.** `_collisionIndex`, `_prevAcceptedIds`, `_prevConfigHash` and the
  measurement caches are all shared mutable state with no locking. Never start a second
  `ResolveCore` while one is running; instead set a "dirty, rebuild again on completion" flag.
  This also preserves the incumbency chain (`_prevAcceptedIds` must reflect the last *committed*
  pass, not an interleaved one).
- **Generation counter for supersede**, mirroring `LabelSurface._generation`: stamp at handoff,
  discard the result in `CommitOnUi` if a newer rebuild has since been requested.
- **Commit `_built*` state on completion, not at start.** Today `_builtSignature`/`_builtStartX/Y`
  are written at the top of `Rebuild()`. That is already the established pattern for an
  in-flight async pass (see `_builtStartX`'s own doc comment distinguishing it from
  `_pointDisplayedStartX`), but the window grows from ~0ms to ~1450ms, so a superseded or
  failed rebuild must not leave `_builtSignature` claiming a build that never landed - or
  `RefreshLabels`' skip path would suppress the rebuild that is actually needed. Track an
  `_inFlightSignature` separately and only promote it in `CommitOnUi`.

**Recommendation: leave `BuildPointPending` on the UI thread** in this stage (it is 75ms and
sits directly on the TextBlock dependency). Moving its non-measurement half to the background
is a later refinement worth maybe 50ms - not worth the extra complexity in the first cut.

### Stage 5 - re-measure on the real 1020

## Expected outcome

UI-thread cost per rebuild: **~1600ms -> ~150ms** (the TextBlock measure + chunked point draw
that genuinely must stay), roughly a 10x cut. The 5s safety-valve rebuild should stop being a
visible freeze. Total CPU work is unchanged - this moves it, it does not reduce it - so
`background busy` will rise correspondingly, which is the point.

Note this composes with, and does not replace, `PHONE-LABEL-PERF-PLAN.md`'s fix #6
(incremental label-surface blit), which attacks the *amount* of work rather than which thread
does it.

## Verification plan

- `UI-thread busy=...%` in the perf flush should drop sharply in windows containing rebuilds -
  the headline number, and the one that maps to the user's actual complaint.
- `Labels/Arbitrate` / `Labels/Curved/Collect` should appear with `onUiThread: false` and
  roughly unchanged totals (same work, different thread). If their totals drop a lot,
  something is being skipped - investigate rather than celebrate.
- Stage 3's zero-measurement-calls-from-`ResolveCore` counter stays at zero.
- **Flicker regression watch, specifically:** the anti-flicker machinery
  (`_prevConfigHash` reuse, `_prevAcceptedIds` incumbency) is the part most exposed by this
  change, since it now commits on a delay. Pan back and forth across a label-dense area and
  watch for labels swapping/jumping between rebuilds - the exact symptoms
  `_prevConfigHash`'s doc comment records as previously-reported bugs.
- Pan continuously during a heavy load and confirm labels still appear (safety valve still
  fires and still commits) rather than never landing because every pass is superseded.

## Open questions for implementation time

- If every rebuild gets superseded during a long continuous pan, labels could stay stale
  indefinitely. Does the safety valve need a "commit even if superseded" escape hatch, or is
  stale-but-translated content acceptable for the duration of a gesture? (Leaning: acceptable,
  since `RepositionOverlaysNow` keeps it tracking the map correctly - but worth watching for
  during Stage 5 rather than pre-solving.)
- Whether `_measureCache` and friends need a lock after all, if a later refinement moves
  `BuildPointPending` to the background too. Not needed for the Stage 4 design as scoped.
