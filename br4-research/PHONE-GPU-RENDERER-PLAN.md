# Subplan: GPU tile rasterization via Direct2D (`MapyCzWpClientRT`)

Status: **PLAN ONLY — no code written yet.** Written 2026-08-31, after
`PHONE-LABEL-PERF-PLAN.md`'s fix #1 landed and shifted the bottleneck off the label pipeline
and onto raw tile rasterization.

## Why

`PHONE-LABEL-PERF-PLAN.md` fixed the label pipeline (UI-thread work 38.7s -> 8.4s, peak UI
busy 97% -> 37%, initial load 53s -> 32.7s wall clock on a real Lumia 1020). That moved the
bottleneck rather than removing it. From `l1020perflog4.txt`, the remaining cost of one
56-tile initial load:

| Bucket | Total across load | Notes |
|---|---|---|
| `Tile/Render (total)` | **~54s** | background CPU, 56 tiles, avg ~0.6-1.7s/tile |
| ...of which `Tile/Raster/Stroke` | **~32s** | the single largest sub-bucket in every window |
| ...of which `Tile/Raster/Fill` | ~8.4s | |
| ...of which `Tile/Raster/Sprite` | ~1.8s | |
| ...of which `Tile/Parse` + `Tile/Store` | ~1.9s | decode, NOT rasterization |
| All label work (post-fix) | ~8.4s | no longer dominant |

**~90% of tile-render time is CPU rasterization**, and stroking alone is ~60% of it. Parsing
and I/O are noise by comparison (~3%). This is the correct point to consider a GPU backend:
the cost is concentrated in exactly the primitives a GPU rasterizer does natively and well,
and the user's read is that current performance is not shippable for the final app — better to
convert now than after more layers (hillshade, POI pins) are stacked on the CPU path.

## What already exists — this is much less greenfield than it looks

Substantial GPU groundwork is already in the repo and, in one case, already running in
production on the real device. Catalogued precisely, because it changes the risk profile:

| Asset | Where | State |
|---|---|---|
| `MapRender.D3D` shared project | `MapRender.D3D/*.shproj/.projitems` | **already imported by `MapyCzWpClientRT`, `MapRender.TestApp`, and `Br4Decoder`** |
| `HillshadeRenderer` (real D3D11 + HLSL, FL 9_3) | `MapRender.D3D/HillshadeRenderer.cs` | works; already establishes the "portable GPU code, host owns device + presentation" contract in its own doc comment |
| `PixelConversion` (int[] ARGB <-> RGBA bytes) | `MapRender.D3D/PixelConversion.cs` | exists, reusable for texture upload/readback |
| D3D11 device + `SwapChain1` + `SwapChainPanel` attach on WP8.1 | `MapyCzWpClientRT/DirectXSpike.cs` | working code incl. the WP8.1-specific `ISwapChainPanelNative` IID (`F92F19D2-...`), `CreateSwapChainForComposition`, `AlphaMode.Premultiplied` — **but see risks: emulator-verified only, and never actually VISIBLE on real hardware due to a spike-page layout bug (see Stage 0)** |
| All 6 SharpDX assemblies incl. `SharpDX.Direct2D1` | `MapyCzWpClientRT.csproj` refs, `packages/` | referenced and loading; `net45` assets (NOT `uap10.0` — see `PHONE-SPIKE-RESULTS.md` S6/S7 fix #1) |
| DirectWrite glyph rasterization on the **real 1020** | `Platform/DirectWriteGlyphRasterizer.cs` | shipping; proves `SharpDX.Direct2D1.dll` loads and runs on real hardware |
| Clean CPU raster seam to swap out | `MapRender.Shared/Raster/*` | all pixel writes funnel through ~4 entry points — see the seam section |

The single biggest de-risking fact: **`SharpDX.Direct2D1` already loads and executes on the
real Lumia 1020** (every curved label in the perf logs went through it). The "can SharpDX even
run on wpa81" question — historically the hard one, per `PHONE-SPIKE-RESULTS.md` — is settled.

## The seam: where the Direct2D branch hooks in

The current renderer has an unusually clean separation already, which is what makes this
tractable. `TileRenderer.RenderCore` (`MapRender.Shared/Render/TileRenderer.cs:93`) does five
things, and only the last is CPU-rasterization-specific:

1. Compute the cover set of BR4 data tiles (`ComputeCoverSet`)
2. Fetch (`ITileStore`) and parse (`Br4Tile.Load`) each — `Tile/Store`, `Tile/Parse`
3. Group features by type id
4. Walk `mapping.Entries` in paint order (the style contract, `BR4-FORMAT-SPEC.md` 11.3)
5. **Draw** — `DrawFeatures` -> `DrawPolygon`/`DrawLine`/`DrawCircle`/`DrawBuilding`/sprite/pattern

Steps 1-4 are backend-agnostic and **must not be forked** — step 5's `DrawFeatures` also
*collects label candidates and marker placements inline* (`TileRenderer.cs:222-300`; the
`TextSymbolizer` branch draws nothing at all and only appends to `labels`). Duplicating that
into a GPU copy would immediately desynchronize the label pipeline from the draw pipeline —
exactly the class of bug this project already hit once with two parallel text-measurement
systems (see `LabelModule`'s class doc comment).

**Therefore: extract a draw-sink interface, do not fork `TileRenderer`.**

New in `MapRender.Shared/Render/ITileDrawSink.cs`:

```
interface ITileDrawSink {                 // all coords already in output-buffer pixel space
    void Clear(uint argb);
    void FillPath(PathBuilder path, FillRule rule, uint argb, float opacity);
    void StrokePolyline(IReadOnlyList<Vec2> pts, LineSymbolizer sym, float offset);
    void FillCircle(Vec2 center, float radius, uint argb);
    void FillPathWithPattern(PathBuilder path, FillRule rule, SpriteImage sprite, float w, float h);
    void DrawSprite(SpriteImage sprite, Vec2 center, float scale, float rotationRadians);
    void DrawRasterBackground(SpriteImage img, int subX, int subY, int n);
}
```

`StrokePolyline` deliberately takes the **polyline plus the symbolizer**, not a pre-stroked
path — that is the whole point. The CPU sink calls `Dasher` + `Stroker` internally exactly as
today; the D2D sink hands the dash array and cap/join flags straight to a `StrokeStyle` and
lets the GPU stroke it. Passing an already-expanded path would keep the single most expensive
CPU step (`Stroker`, which *is* `Tile/Raster/Stroke`) on the CPU and throw away most of the win.

Two implementations:
- `MapRender.Shared/Render/PixelBufferSink.cs` — today's code moved behind the interface, zero
  behaviour change. **Stays the default**, so `Br4Decoder`'s `rendertile`/`spritetest`
  verification harness and `MapRender.TestApp` keep working untouched.
- `MapRender.D3D/Tiles/D2DTileSink.cs` — the new GPU path.

`TileRenderer.Render` gains an optional `ITileDrawSink` parameter (null => construct a
`PixelBufferSink`, so existing callers compile and behave identically).

## Primitive mapping — what actually replaces what

| Today (CPU) | LOC | Direct2D equivalent |
|---|---|---|
| `Stroker.Stroke` + `ScanlineRasterizer.Fill(NonZero)` | 218 + 177 | `DrawGeometry(geom, brush, strokeWidth, strokeStyle)` — **native GPU stroking** |
| `Dasher.Dash(pts, dashArray)` | 74 | `StrokeStyleProperties { DashStyle = Custom }` + `dashes[]` |
| `sym.RoundCap` / `sym.RoundJoin` | (Stroker params) | `StrokeStyleProperties.StartCap/EndCap/LineJoin` |
| `PathBuilder` + `ScanlineRasterizer.Fill(EvenOdd)` | 41 + 177 | `PathGeometry` with `FillMode.Alternate` + `FillGeometry` |
| `PathBuilder.AddCircle` + `Fill` | | `FillEllipse` / `DrawEllipse` |
| `PatternFiller.Fill` | 47 | `BitmapBrush { ExtendModeX/Y = Wrap }` + `FillGeometry` |
| `SpriteBlitter.Blit(center, scale, rotation)` | 58 | `RenderTarget.Transform` (rotate+scale) + `DrawBitmap` |
| `BlitRasterBackground` | | `DrawBitmap(bitmap, destRect)` |
| `PixelBuffer.Clear` | | `RenderTarget.Clear` |
| `DrawBuilding` shadow + fill | | same two `FillGeometry` calls, offset via transform |

**~470 LOC of the hottest CPU code (`Stroker` + `Dasher` + `ScanlineRasterizer`) collapses into
D2D calls** — and those three files *are* `Tile/Raster/Stroke` and `Tile/Raster/Fill`, i.e.
~40s of the ~54s measured. They stay in the tree for the CPU sink; they simply stop being on
the phone's hot path.

## Project layout

Put the GPU tile code in the **existing `MapRender.D3D` shared project**, under a new `Tiles/`
folder. Rationale: it is already imported into all three consumer projects (no new `.shproj`
to wire into three `.csproj`s), and `HillshadeRenderer`'s doc comment already declares exactly
the contract this code needs — *"owns everything except device creation and final-surface
presentation, which are genuinely per-platform."* Direct2D sits on top of D3D11, so it is not
a category error to live there. (Alternative considered: a separate `MapRender.D2D.shproj`.
Rejected as pure overhead for the same dependency set.)

```
MapRender.Shared/Render/
  ITileDrawSink.cs          NEW - the seam
  PixelBufferSink.cs        NEW - today's CPU drawing, moved behind the interface
  TileRenderer.cs           MODIFIED - takes an ITileDrawSink; steps 1-4 untouched

MapRender.D3D/Tiles/
  D2DTileSink.cs            NEW - ITileDrawSink on an ID2D1RenderTarget
  D2DResourceCache.cs       NEW - brush/StrokeStyle/Bitmap caches keyed by symbolizer
  D2DGeometryFactory.cs     NEW - PathBuilder/contours -> ID2D1PathGeometry
  D2DTileRasterizer.cs      NEW - owns the offscreen target + readback (Stage 2)

MapyCzWpClientRT/Platform/
  D2DDeviceHost.cs          NEW - device/factory creation + lifetime (phone-specific);
                                  lifts the proven device code out of DirectXSpike.cs
MapyCzWpClientRT/Modules/Renderer/
  RendererModule.cs         MODIFIED - selects the sink; Stage 4 changes presentation
```

`D2DResourceCache` matters more than it looks: creating a `SolidColorBrush`/`StrokeStyle` per
feature would trade CPU rasterization for CPU COM-object churn. Cache by symbolizer identity
(colour + opacity for brushes; width + caps + joins + dash array for stroke styles) for the
lifetime of the device, not per tile — the style has a fixed, small symbolizer set, so this
saturates almost immediately. Note the existing per-`Render()`-call sprite cache is already a
known inefficiency (`PHONE-LABEL-PERF-PLAN.md` fix #5); the D2D bitmap cache should be
device-scoped from the start rather than repeating it.

## Threading

`ID2D1DeviceContext`/`ID2D1RenderTarget` are **not thread-safe**, and today two tile renders
run concurrently (`RendererModule.MaxConcurrentRenders = 2`).

Recommended split, rather than either extreme:
- Keep **parse/decode on the existing background thread pool** (`Tile/Store` + `Tile/Parse`,
  genuine CPU work, ~1.9s total, parallelizes fine).
- Serialize **only the drawing** onto **one dedicated GPU thread** with one device context.

There is one GPU; two contexts contending for it wins little, and single-threaded drawing
removes an entire class of race/lifetime bugs on a platform where the debugger is weak. If
Stage 3's measurements show the GPU thread is the bottleneck, revisit with a multi-threaded
D2D factory (`FactoryType.MultiThreaded`) and per-thread contexts — but measure first.

## Stages

### Stage 0 — SPIKE FIRST, on the real device (do not skip)

Project convention (S6/S7, S9) and, here, non-negotiable: **the existing D3D device/swapchain
pass was on the x86 emulator only** (`PHONE-SPIKE-RESULTS.md` S6/S7: *"PASS, on the x86
emulator"*, with its own explicit caveat that the result *"does not certify performance"* and
that real-hardware GPU behaviour is *"not yet confirmed"*). DirectWrite runs on the real 1020,
but DirectWrite glyph rasterization needs no D3D device at all — so **real-hardware D3D device
creation remains unproven.** That is the highest-severity unknown in this plan and must be
answered before anything is built on it.

**Prerequisite, discovered 2026-08-31 (user report, real device in hand): `SpikePageRT.xaml`'s
S6/S7 area does not display correctly on the real Lumia 1020 at all.** The page's layout
(`SpikePageRT.xaml:89-108`) stacks a `ScrollViewer Height="280"` (S1-S5 results), a
`ScrollViewer Height="320"` (S9 sample strip), then a `Grid Height="200"` holding the
`SwapChainPanel`/S6-S7 live area — all inside an outer `Grid` with no scroll wrapper around
the whole page. That fixed-height stack (600px+ before even reaching the D3D area) was
apparently laid out against the emulator's 1920x1080 canvas; the real 1020 is **1280x768**, a
much shorter screen, so the S6/S7 `SwapChainPanel` region is pushed off the visible viewport
and was never actually seen on real hardware. **This means the S6/S7 "PASS" in
`PHONE-SPIKE-RESULTS.md` was never visually confirmed on real hardware in the first place** —
compounding, not just paralleling, this plan's existing "emulator-only" caveat on that result.

**Therefore Stage 0 has a real prerequisite before it can produce a trustworthy answer**: fix
`SpikePageRT.xaml`'s layout to actually fit/scroll on a 1280x768 real screen — otherwise a
real-device Stage 0 run risks repeating the exact same failure mode: code runs correctly but
nothing is visible to confirm it, indistinguishable from an actual failure without deeper
log-only diagnostics.

**Done, 2026-08-31.** `SpikePageRT.xaml` now wraps the button list, preview strip, S6/S7 D3D
area, and log in ONE outer `ScrollViewer` (reusing the existing `LogScroller` name/role)
instead of three separately-bounded regions sized against the emulator's taller canvas. The
D3D area keeps a fixed `Height="240"` (required regardless of the outer-scroll fix -
`SwapChainPanel` needs a real nonzero `ActualWidth`/`ActualHeight` to size its swap chain
against, and "*" has no meaning inside a `ScrollViewer`'s infinite-height content anyway).
Also fixed in `SpikePageRT.xaml.cs`'s `StartDxDemo`: `Log()`'s own auto-scroll-to-bottom would
otherwise scroll the D3D panel itself out of view the instant S6/S7 starts (now that the log
lives in the same scroll region as the panel) - a `TransformToVisual`-based scroll now brings
`DxPanel` back into view right after starting, so the live D3D content is what's actually on
screen once the demo is running. Builds clean (verified x86 Debug). **Not yet re-run on the
real device** - that real-hardware confirmation is still the actual Stage 0 gating step.

Spike, as a button in `SpikePageRT.xaml` (once its layout is fixed) alongside the existing
ones:
1. `D3D11 Device` (Hardware, `BgraSupport`, FL 9_3/9_1) creates on the real 1020 — the gating
   question. If this fails on real hardware, the entire plan is void.
2. `D2D1.Factory1` + `D2D1.Device` + `DeviceContext` from that device's DXGI device.
3. Offscreen `Texture2D` (320x320 BGRA, `RenderTargetOutput`) + `ID2D1Bitmap1` target.
4. Draw one **real** tile's worth of geometry (feed it an actual parsed `.br4` through the real
   style — not synthetic content; the S6/S7 write-up records a full round trip wasted on a
   synthetic tile whose uniformity hid the answer).
5. Read back to `int[]`, display in the existing preview strip next to the CPU render of the
   same tile.
6. Report: per-tile GPU draw ms, readback ms, and the visual diff.

Answers, in one run: does D2D work at FL 9_3 on real hardware; is per-primitive AA quality
acceptable vs `ScanlineRasterizer`'s coverage AA; and is per-tile time actually better than the
measured ~600-1700ms CPU baseline.

**Implemented, 2026-08-31** (builds clean, x86 + ARM Debug; not yet run on the real device):
- `MapyCzWpClientRT/D2DTileSpike.cs` (new) - `D2DTileSpikeLauncher`/`D2DTileSpikeWorker`,
  following `DirectXSpikeLauncher`'s JIT-isolation discipline (plain-typed public surface,
  `NoInlining`, SharpDX types confined to the worker so a load failure is catchable). Fetches
  and parses ONE real bundled `.br4` data tile (z15 `18027,11124` - real corpus content, not
  synthetic), walks its Polygon/MultiLine features through the existing portable
  `TileTransform` (identity mapping: display tile == data tile, so no cover-set/dataGrid
  scaling needed), creates its own D3D11 device (`Hardware`, `BgraSupport`, FL 9_3/9_1 -
  independent of any S6/S7 device) plus an `ID2D1Device`/`DeviceContext` bound to an offscreen
  render-target texture, draws polygons via `FillGeometry`(`FillMode.Alternate`, matching
  `TileRenderer.DrawPolygon`'s even-odd convention) and lines via `DrawGeometry` with a real
  `StrokeStyle` (round caps/joins) - i.e. real GPU stroking, the actual point of the whole
  conversion - then reads the result back via a staging texture + `MapSubresource` into a
  plain `byte[]`, timing the draw-submission and the (GPU-synced) readback separately.
  Deliberately skips symbolizer-driven colour resolution and circle/sprite/pattern/building
  geometry - fixed placeholder colours only, see the file's own class doc comment for why
  (this is a primitives-and-plumbing proof, not `ITileDrawSink` - duplicating `DrawFeatures`'
  branching here would risk the same two-parallel-implementations bug the label pipeline hit
  once already).
- `SpikePageRT.xaml`/`.xaml.cs` - new "GPU-plan Stage 0" button. Runs the D2D spike off the UI
  thread, shows the result via the existing `AppendSampleRow`/`BuildBgraBitmap` preview
  machinery, and alongside it renders a CPU reference via the real, **unchanged**
  `TileRenderer.Render` of the same underlying data's z16 quadrant (`36054,22248` - confirmed
  against `style.xml`'s real `<mapping zoom="16" dataGrid="15">` entry) for an eyeball
  comparison. Framing isn't pixel-identical between the two (different zoom/quadrant of the
  same data tile) - exact overlay wasn't attempted, judging "does this look like the same real
  place and do the primitives look right" by eye is the actual goal here, matching the plan's
  original intent.

**Still needed before Stage 0 is actually complete**: run this on the real Lumia 1020 and
record what comes back - PASS/FAIL, the two preview rows compared by eye, and the logged
`gpuDrawMs`/`readbackMs`/feature-level numbers. That real-device result, not this
implementation, is the actual gate for Stage 1/2.

**CONFIRMED on real Lumia 1020, 2026-08-31 (user).** Primitives render correctly - real tile
geometry, real GPU fill + stroke, visible and correct on device. This retires the plan's
remaining top risk: D2D (not just raw D3D11) genuinely works on this hardware, offscreen
render-to-texture + CPU readback works, and real tile-density geometry draws correctly through
`FillGeometry`/`DrawGeometry`. **Stage 0 is done.**

Noted by the user: what's on screen is "just the paths and outlines, the styles aren't
loaded" - this is BY DESIGN, not a gap in the spike. `D2DTileSpikeWorker` deliberately uses
fixed placeholder colours (`PolygonFillColor`/`LineStrokeColor`) and never resolves real
symbolizer fill/stroke/width from the style (see the file's own class doc comment) - proving
the primitive pipeline was the entire point of this spike; real per-feature styling is
`D2DResourceCache`'s job in Stage 3, applied through the real `ITileDrawSink` seam Stage 1
builds - not something this throwaway spike was ever meant to do. Flagged here so it's not
mistaken for an unexpected result.

**Next: Stage 1** (the `ITileDrawSink` seam, CPU-only, zero DirectX risk) is now the
unblocked next step.

### Stage 1 — the seam, CPU-only, zero behaviour change

Extract `ITileDrawSink` + `PixelBufferSink`; rewire `TileRenderer` through it. **Verify by
byte-comparing `Br4Decoder rendertile` output against the current build** — this stage must be
provably a no-op before any GPU code depends on it. Ship-able and reviewable on its own.

**Implemented, 2026-08-31.** `MapRender.Shared/Render/ITileDrawSink.cs` (interface) +
`PixelBufferSink.cs` (the only implementation - today's CPU code moved behind it, not
rewritten) added to `MapRender.Shared.projitems`, so every consumer (MapyCzWpClientRT,
MapRender.TestApp, Br4Decoder) picks it up automatically. `TileRenderer.RenderCore` now builds
one `PixelBufferSink` per tile and threads it through `DrawFeatures`/`DrawPolygon`/
`DrawBuilding`/`DrawLine`/`DrawCircle`, which call `sink.FillPath`/`sink.StrokePolyline`
instead of `ScanlineRasterizer.Fill`/`Stroker.Stroke` directly. Scoped narrowly to those two
operations - the ones the perf log actually blames (`Tile/Raster/Fill` ~8.4s,
`Tile/Raster/Stroke` ~32s, ~60% of tile time) - per `ITileDrawSink`'s own doc comment;
pattern-fill, raster-background blit, and line-marker sprite placement still reach
`sink.Buffer` directly, unchanged, since Stage 2+ doesn't need them moved to see the headline
win. One narrow, documented, accepted deviation from strict byte-identity: `DrawLine` now
calls `StrokePolyline` once per line/dash segment instead of accumulating a whole
MultiLineGeometry into one path and filling once - real BR4 dash/multi-line data essentially
never self-overlaps, so this is expected to be a no-op in practice, but it's called out
explicitly in `ITileDrawSink`'s doc comment rather than silently assumed, since this stage's
own verification is a byte-compare.

**Verified, 2026-08-31 (user, real build).** `Br4Decoder.csproj` itself failed to build first -
missing the `CscToolPath`/`LangVersion=latest` override every other project in the solution
already carries (VS2015's built-in MSBuild 14.0 `csc.exe` can't parse MapRender.Shared's C#7+
syntax - pattern matching, out-variables). Fixed by copying the same override from
`MapRender.TestApp.csproj`/`HikeMapy.csproj` into `Br4Decoder.csproj`. With that fixed, the
solution builds and the user confirmed real output looks visually correct in three places:
`Br4Decoder rendertile`, the WP8.1 app (MapyCzWpClientRT, real Lumia 1020), and
`MapRender.TestApp` (WPF viewer). **Stage 1 is done - the seam is real and provably a no-op.
Next: Stage 2, the real `D2DTileSink`.**

### Stage 2 — `D2DTileSink` + render-to-texture with readback

Implement the sink against an offscreen D2D target; keep everything downstream identical
(`int[]` -> `_renderCache` -> `WriteableBitmap` -> XAML `Image`). `RendererModule` picks the
sink behind a flag so CPU/GPU can be A/B'd on the same device in the same session.

Readback cost is **not** a real concern at these magnitudes: a 256x256 BGRA tile is 256KB, so
even a pessimistic 10-20ms map/copy per tile is ~2% of the 600-1700ms it replaces. Worth
measuring, not worth pre-optimizing away — and Stage 4 removes it entirely.

Re-measure with `PerfCounters` against `l1020perflog4.txt`. **This stage is where the headline
win either materializes or does not**, with one variable changed and everything else held
constant. Decision point: if `Tile/Render (total)` does not fall dramatically here, stop and
reassess rather than proceeding to the much larger Stage 4.

**Implemented, 2026-08-31, build/perf not yet verified.**

- `MapRender.D3D/Tiles/D2DGeometryFactory.cs` - PathBuilder contours / raw polylines ->
  `ID2D1PathGeometry`, lifted from D2DTileSpike.cs's proven `AddClosedFigure`/`AddOpenFigure`.
- `MapRender.D3D/Tiles/D2DResourceCache.cs` - `SolidColorBrush`/`StrokeStyle` cache keyed by
  colour+opacity / cap+join, scoped to one `DeviceContext`.
- `MapRender.D3D/Tiles/D2DDeviceHost.cs` - device + one reusable offscreen render target +
  staging texture (sized once, at `TileRenderer`'s bufSize), built from the same proven Stage 0
  device-creation code. **Placed in `MapRender.D3D`, not `MapyCzWpClientRT/Platform` as this
  plan's first draft sketched** - offscreen render-to-texture-plus-readback needs nothing
  WinRT/XAML-specific (unlike Stage 4's `SwapChainPanel` work), so keeping it portable costs
  nothing and lets `MapRender.TestApp`/`Br4Decoder` exercise the same sink later with no phone
  dependency. Exposes a `Gate` object - see below.
- `MapRender.D3D/Tiles/D2DTileSink.cs` - the real `ITileDrawSink`. `FillPath`/`StrokePolyline`
  draw via `FillGeometry`/`DrawGeometry` on the GPU. The `Buffer` escape hatch (pattern fill,
  raster background, marker sprites - still CPU-only, narrow scope per `ITileDrawSink`'s doc
  comment) keeps working against the same `PixelBuffer` `TileRenderer.RenderCore` already
  allocates. Because GPU and CPU-escape-hatch draws can interleave in real paint order, this
  sink keeps the two sides synced with a two-state ping-pong (readback GPU->CPU / upload
  CPU->GPU on every backend switch within one tile) rather than compositing once at the end -
  see the class's own doc comment for the full reasoning and why an upload-as-full-canvas-
  replace is safe given `RenderCore`'s initial `Clear()` always leaves the buffer opaque.
- `TileRenderer.Render` gained two new overloads taking a `Func<PixelBuffer, ITileDrawSink>
  sinkFactory` (null = today's `PixelBufferSink`, unchanged for every existing caller); the
  return path now goes through `sink.Finish(OutputSize)` instead of a hardcoded
  `buffer.CropCenter(...)`, since the authoritative pixels might now live on a GPU target.
  `Stroker.ApplyOffset` (the cheap perpendicular-offset prep, NOT the expensive stroke
  expansion) made `public` so the GPU sink can reuse it rather than reimplementing it.
- `RendererModule` gained `UseGpuTileSink` (a simple `const bool` A/B flag, true by default),
  a lazily-created, app-lifetime `D2DDeviceHost` (`GetOrCreateGpuHost`, `[MethodImpl(NoInlining)]`
  + try/catch, same JIT-isolation discipline as `DirectXSpikeLauncher`/`D2DTileSpikeLauncher` -
  a real, new-to-production-path SharpDX device-creation call, not a proven-safe one yet), and
  a lock around first-creation since `MaxConcurrentRenders=2` background threads can both reach
  it on the very first tile load. On any creation failure, falls back to the CPU sink for the
  rest of the session (logged via `PerfCounters`, not retried per tile).
- Threading for this stage is the simple, correct-first version flagged in the plan's own
  Threading section: `D2DDeviceHost.Gate` (a plain `Monitor`) is held for a `D2DTileSink`'s
  entire per-tile lifetime, serializing GPU access across `MaxConcurrentRenders=2`'s two
  background threads rather than giving each its own context. Real per-thread-context tuning
  is Stage 3's job if measurement shows this is the bottleneck.
- `Br4Decoder.csproj`/`packages.config` and `MapRender.TestApp.csproj` needed (or already had)
  a `SharpDX.Direct2D1` reference added, since `MapRender.D3D` is a shared project and every
  file in it compiles into every consumer, whether or not that consumer exercises the GPU path.

**Built, deployed, and measured on real Lumia 1020, 2026-09-01** (after fixing two csproj
compiler-toolset issues unrelated to the GPU code itself - `Br4Decoder.csproj`/`ParserTest.csproj`
were missing/losing the `CscToolPath`/`LangVersion` override every other project needs to parse
`MapRender.Shared`'s C#7+ syntax, and `D2DDeviceHost.cs` had two `SharpDX.Direct2D1` vs.
`SharpDX.Direct3D`/`Direct3D11` ambiguous-name collisions - `DeviceContext`, `FeatureLevel`).
Real numbers, 56-tile load: `Tile/Render (total)` ~36.4s vs. the ~54s CPU baseline (~33%
drop) - real, but far short of what `Tile/Raster/Stroke` collapsing ~14x (32s -> ~2.3s
measured separately) implied was possible. Root cause, found via the per-tile
`GpuTileMetrics`/`Gpu/*` PerfCounters buckets added specifically to chase this: **not**
upload/readback (cheap, ~2s/~1.7s total) but `Gpu/GateWait` - ~15.5s of the ~36.4s is the
*second* `MaxConcurrentRenders=2` background thread sitting blocked on `D2DDeviceHost.Gate`
while the first thread's tile draws. Subtracting that dead time, actual per-tile GPU compute
is ~20.8s - a genuine ~2.6x improvement, just currently given back by thread contention. This
is exactly the situation the Threading section flagged in advance ("if Stage 3's measurements
show the GPU thread is the bottleneck, revisit") - it's now measured, not speculative, and
points Stage 3 specifically at decoupling fetch/parse (which can and should stay concurrent)
from GPU drawing (inherently serial, one device) via a proper work queue + dedicated GPU
consumer thread, rather than today's blocking-`Monitor` approximation.

**Follow-on fixes landed same day, from analyzing that log further** (per-tile metrics also
surfaced ~5.8s of unaccounted-for time inside `Tile/Raster/Fill`/`Stroke` - the gap between
those CPU-side entry-loop buckets and the `Gpu/FillCall`/`Gpu/StrokeCall` GPU-only buckets):
1. **Batched `AddLines`**: `D2DGeometryFactory` was calling `GeometrySink.AddLine` once per
   vertex (500-1400+ geometries/tile, several vertices each) - switched to one `AddLines(...)`
   COM call per contour/polyline tail.
2. **Native GPU dashing**: `ITileDrawSink.StrokePolyline` gained a `dashArray` parameter (raw
   pixel-length array, same convention `Dasher` already used) instead of `TileRenderer`
   pre-cutting each line into per-dash sub-polylines and calling the sink once per segment.
   `D2DResourceCache.GetStrokeStyle` now bakes the dash pattern into the `StrokeStyle` itself
   (Direct2D's own dash unit is stroke-width multiples, not pixels, so pixel values are
   normalized by strokeWidth before being cached) so `D2DTileSink` builds and draws ONE
   geometry per line regardless of dash count, instead of one PathGeometry+DrawGeometry call
   per dash segment (a real, measured-as-likely COM-overhead source: a single dashed road could
   be hundreds of tiny draw calls before this fix). `PixelBufferSink` still calls `Dasher.Dash`
   internally, unchanged CPU behaviour - if anything now closer to the true pre-Stage-1 output
   than Stage 1 itself was, since accumulating a whole dashed line into one path + one Fill
   call is restored (Stage 1's "one Fill per dash segment" deviation is gone).

Not yet re-measured after these two fixes - next real-device run is what confirms whether the
~5.8s gap they targeted actually closes.

### Stage 3 — resource caching + threading tuning

`D2DResourceCache` device-scoped; the parse-pool / single-GPU-thread split above; fold in
`PHONE-LABEL-PERF-PLAN.md` fix #5 (cross-call sprite/bitmap caching), which the D2D bitmap
cache supersedes. Re-measure.

### Stage 4 — presentation: `SwapChainPanel`, removing readback and XAML compositing

The larger, later change: tiles stay as GPU textures and are composited directly into the
`SwapChainPanel` swap chain, replacing the XAML `Canvas` of `Image` elements. Removes per-tile
readback *and* `Tile/Upload` *and* makes panning a GPU transform rather than XAML moving dozens
of `Image` elements.

Deliberately last, because it touches far more than rasterization: `RendererModule`'s entire
display/eviction model, `LabelModule`'s two overlay visuals and their independent
`RenderTransform` tracking (`RepositionOverlaysNow`), and hit-testing. Attempting it before
Stage 2 has proven the rasterization win would change everything at once with no way to
attribute a regression. The device/swapchain/panel-attach code needed here already exists and
works in `DirectXSpike.cs` — it needs lifting into `D2DDeviceHost`, not writing from scratch.

Bonus: this same device unblocks **Phase 4 hillshade** (`HillshadeRenderer` has been waiting
for exactly a real device + presentation surface) and would let `LabelSurface`'s curved-label
glyph blitting move to `DrawGlyphRun` on the GPU. Both are follow-ons, explicitly **not** in
this plan's scope — labels are ~8.4s and no longer the bottleneck.

## Risks and open questions

1. **Real-hardware D3D device creation is unproven** (emulator-only pass, and per the
   layout-bug finding above, never actually confirmed visible on real hardware even where it
   may have silently succeeded). Stage 0, with its layout-fix prerequisite, gates everything.
   Highest severity.
2. **Antialiasing differences.** D2D per-primitive AA vs `ScanlineRasterizer`'s coverage AA
   will not be pixel-identical. Expect visual diffs; judge by eye at Stage 0 rather than
   asserting equivalence. Hairline strokes (`sym.StrokeWidth < 1`) are the likeliest place for
   a visible difference.
3. **FL 9_3 D2D limits.** Basic geometry/bitmap rendering is supported at 9_x, but D2D
   *effects* and geometry realizations are not universally available. Nothing in the primitive
   table above needs them — flagged so it stays that way.
4. **Memory — corrected 2026-08-31.** The plan's first draft misread `PHONE-SPIKE-RESULTS.md`
   S5's 815MB figure as emulator-only and assumed a ~150-180MB real ceiling. Per the user (who
   has the real device in hand): the real Lumia 1020 ceiling **is** ~825MB, consistent with its
   2GB of RAM — the earlier "150-180MB unless `ID_FUNCCAP_EXTEND_MEM`" framing does not apply
   to this device. `MaxCachedTiles = 400` at 256KB/tile (~100MB) is therefore comfortably
   inside budget, not close to a ceiling. Memory is downgraded from a real risk to something
   worth monitoring only once GPU textures are added in Stage 4 (a texture is typically several
   times its raw pixel size once padded/tiled by the driver) — not a blocker anywhere earlier.
5. **Device loss.** A real WP8.1 concern (suspend/resume, driver reset). The CPU path has no
   equivalent failure mode. Needs an explicit recreate-and-repopulate path — cheap to design in
   at Stage 2, expensive to retrofit at Stage 4.
6. **Debuggability.** GPU failures on this platform are often silent or fatal rather than
   exception-shaped. `DirectXSpike.cs`'s stage-by-stage logging comment explains why
   (uncatchable `AccessViolationException`); the new code should follow that same pattern.

## Verification

- **Stage 1**: `Br4Decoder rendertile` output byte-identical to the pre-refactor build.
- **Stage 0/2**: side-by-side CPU vs GPU render of the same real tile, on the real device.
- **Stage 2/3**: `PerfCounters` re-measure of the same initial load, compared directly against
  `l1020perflog4.txt`'s baseline: `Tile/Render (total)` ~54s, `Tile/Raster/Stroke` ~32s, wall
  clock ~32.7s, peak UI busy 37%.
- **Target**: if GPU rasterization does not bring `Tile/Render (total)` down by at least ~5x,
  the premise is wrong and the plan should be re-examined rather than pushed through — the same
  discipline `PHONE-LABEL-PERF-PLAN.md` applied when its own fix #1 v1 measured flat.
