# Subplan: rasterized text for `MapyCzWpClientRT`

Delta to `PHONE-APP-PLAN.md`'s **Stage 3 (Labels)**, which is built and working but too slow.
Everything else in that plan still holds; this file only replaces *how label pixels get onto
the screen*.

## Why

The current `LabelModule` puts **one XAML `TextBlock` per character** for curved labels (road/
trail names), each with its own `RotateTransform`, and multiplies that by `HaloCopies` offset
copies to fake an outline. Measured on the emulator, a normal view produces:

```
placed=270  ->  elems=4657          (~17 XAML elements per label)
draw complete: 800ms wall-clock
```

Two separate consequences, both reported from the device:

1. **Rebuilds are expensive** — ~800ms of `TextBlock` construction, chunked across frames to
   avoid freezing the UI thread, which trades a freeze for a long visible fill-in instead.
2. **Panning is slow even when nothing rebuilds** — ~4fps over already-rendered area with the
   perf log silent (so app code was under its 8ms threshold). Fast code + slow frames means the
   cost is XAML's own per-frame compositing of a ~4700-element visual tree, which no amount of
   application-level optimization can fix. A `BitmapCache` was added as a stopgap and helps
   *panning* specifically, but it does not reduce element count or rebuild cost.

`TextBlock`-per-glyph is fundamentally the wrong primitive at this volume. This subplan replaces
it with real glyph rasterization into a single bitmap surface.

**The structural wins, beyond raw speed:**
- The label layer becomes **one `Image`** instead of thousands of elements — panning composites
  one texture, and XAML's layout system stops being involved in label drawing at all.
- Label drawing moves **off the UI thread entirely** (it becomes pure `int[]` pixel math), which
  the XAML-element approach could never do — `UIElement`s can only be created on the UI thread.
- It makes **incremental redraw possible** (Stage 5) — with a bitmap surface anchored in map
  space, a pan can block-copy the still-valid pixels and rasterize only the newly exposed strips.
  With XAML elements there is no equivalent.

## Decisions taken (asked and answered, 2026-08-30)

| Decision | Choice | Note |
|---|---|---|
| Glyph rasterization source | **SharpDX DirectWrite** | Synchronous, full control. **Unproven on this host — see Stage 0.** |
| First-cut scope | **Curved labels only** | ~85% of the element count for much less work. Point labels stay XAML for now. |
| Fonts | **Bundle the 6 real style faces** | Honors `face-name` properly; all 6 TTFs already in the repo. |
| Incremental/scrolling surface | **Later** | Stage 1-4 must not preclude it; Stage 5 adds it. |

## What the real style actually needs

Measured from the bundled `Assets/MapData/style.xml`, not assumed:

```
face-name="Liberation Sans Narrow Bold"   1475 uses
face-name="Inter Regular"                  122
face-name="Inter Bold Italic"               39
face-name="Inter Bold"                      37   <-- TTF NOT in the repo
face-name="Tinos Bold Italic"               26
face-name="Inter Italic"                    15
(+ Noto CJK/Thai/Tifinagh/... - foreign scripts, irrelevant for Czech maps)
```

20 distinct `size=` values (7-30). So the realistic atlas key space is **~6 faces x the sizes
actually used**, heavily dominated by one face. Available TTFs live in
`hajveslezsku/z16/har_extracted/wasm/styles/17/108/fonts/` (URL-encoded names, e.g.
`Liberation%20Sans%20Narrow%20Bold.ttf`).

**Resolved (was an open gap):** `Inter Bold` is referenced 37 times; its TTF was believed missing
from the repo, but a real `Inter Bold.ttf` was found under `hajveslezsku/z6/.../fonts/` (a
different capture than the z16 one the other 5 faces came from) during the S9 samples work. No
synthetic-bold substitution needed - all 6 real faces are now bundled as-is in `Assets/Fonts/`.

---

## Stage 0 — SPIKE FIRST: prove DirectWrite works on this host

**Nothing below Stage 1 gets built until this passes.** This is not ceremony - it is the exact
failure mode this project already hit once, documented in `PHONE-SPIKE-RESULTS.md`: SharpDX's
`uap10.0` build **installed cleanly, compiled cleanly, and then threw `FileLoadException` at
runtime** because it referenced Windows 10 contracts WP8.1 doesn't have. NuGet's compatibility
grid, the installer, and a clean build all agreed and were all wrong, because all three check
type shapes rather than runtime assembly identity.

`SharpDX.Direct2D1` (which is where SharpDX puts the `SharpDX.DirectWrite` namespace) is **not
currently in `packages/`** and has never been loaded on this host. Treat it as unproven.

**Prerequisite:** acquire `SharpDX.Direct2D1` 4.2.0, and reference `lib\net45\` — *not*
`lib\uap10.0\` - per the established fix (see `MapyCzWpClientRT.csproj`'s existing SharpDX
reference comments for the full reasoning).

**Structure the spike behind the `DirectXSpikeLauncher` pattern** (`NoInlining` + `object`-typed
signatures) so an assembly-load failure produces a catchable, logged error instead of a JIT-time
crash with no output. That lesson is already written down in `PHONE-APP-PLAN.md`'s S6/S7 section;
reuse it rather than rediscovering it.

Add as `S9` to `SpikePageRT.xaml`:

| Sub-check | Question | Pass criteria |
|---|---|---|
| 9.1 assembly loads | Does `SharpDX.Direct2D1.dll` (net45) load at runtime on wpa81? | `new SharpDX.DirectWrite.Factory()` returns without `FileLoadException` |
| 9.2 bundled font loads | Can DirectWrite read a TTF from the package? | `FontFile` from `Package.Current.InstalledLocation` path -> `FontFace` constructs. **Try the plain file-path reference first**; only if that fails is a custom `FontFileLoader`/`FontCollectionLoader` needed (much fiddlier) |
| 9.3 glyph indices + metrics | `FontFace.GetGlyphIndices` / `GetDesignGlyphMetrics` return sane values | Advances scale correctly by `size / Metrics.DesignUnitsPerEm`; a known string's total width is close to the current `MeasureAdvance` result |
| 9.4 alpha texture | `GlyphRunAnalysis.CreateAlphaTexture` produces usable coverage | Non-empty byte array; bounds from `GetAlphaTextureBounds` match the glyph |
| 9.5 **antialiasing quality** | Which `TextureType` + `RenderingMode` gives grayscale AA? | `Aliased1x1` is 1 byte/px but *aliased* (hard edges). `ClearType3x1` is 3 bytes/px subpixel - averaging the triplet into one alpha is the usual way to get grayscale AA. **Measure both and look at them**, don't assume |
| 9.6 thread affinity | Can rasterization run off the UI thread? | Create factory + rasterize glyphs from an `IBackgroundRunner` body. DirectWrite objects are generally agile, but confirm - Stage 3's whole design depends on it |
| 9.7 cost | How long does one glyph take? | Time 200 glyph rasterizations. Feeds the atlas warm-up strategy |

**If 9.1 or 9.2 fails**, stop and reconsider: fall back to the `RenderTargetBitmap` atlas
approach (confirmed present in the WP8.1 `Windows.winmd` - `RenderTargetBitmap`, `RenderAsync`,
`GetPixelsAsync` all verified), which uses the system text engine and also supports bundled TTFs
via a `TextBlock`'s `FontFamily`. Its cost is that `RenderAsync` is async, so atlas warm-up needs
a "glyph not ready yet" path. **Record the result either way in `PHONE-SPIKE-RESULTS.md`** - a
negative result here is genuinely valuable and changes the plan.

---

**Status (2026-08-30): Stages 0-4 built and compiling clean (x86+ARM). Not yet run on device -
see the "Not yet verified" note at the end of this file before trusting any of it visually.**

## Stage 1 — `GlyphAtlas`: cached alpha masks

**New:** `MapRender.Shared/Text/GlyphAtlas.cs`, `GlyphMask.cs`, `IGlyphRasterizer.cs`
**New:** `MapyCzWpClientRT/Platform/DirectWriteGlyphRasterizer.cs`

```csharp
// MapRender.Shared - portable, no platform types
public sealed class GlyphMask
{
    public byte[] Coverage;   // width*height, 0..255 alpha only - NO color
    public int Width, Height;
    public float BearingX, BearingY; // offset from pen origin to mask top-left
    public float Advance;            // pen advance for this glyph
}

public interface IGlyphRasterizer
{
    GlyphMask Rasterize(string faceName, float size, char ch);
    float MeasureAdvance(string faceName, float size, char prev, char ch); // kerned pair
}

public sealed class GlyphAtlas  // caches (faceName, size, char) -> GlyphMask
```

**Masks are alpha-only, never colored.** Fill and halo colors vary per symbolizer, so baking
color into the atlas would explode the key space; instead the blitter tints a mask with any
color at draw time. This is the single most important shape decision in this stage - it keeps
one atlas entry per (face, size, char) regardless of how many color combinations use it.

Platform side implements `IGlyphRasterizer` over DirectWrite (`FontFace` -> `GlyphRun` ->
`GlyphRunAnalysis.CreateAlphaTexture`). It lives under `Platform/` per
`PHONE-APP-PLAN.md`'s rule that platform types appear nowhere else.

**Font resolution:** map `face-name` -> bundled TTF path. Copy the 6 TTFs into
`Assets/Fonts/` as `Content` (they are ~2MB total; `Assets/MapData/` is already ~11MB). Handle
the missing `Inter Bold` explicitly with a documented substitution, and **log once** when a
substitution happens so it doesn't become invisible folklore.

**Memory:** worst case ~6 faces x 20 sizes x ~140 chars x ~500 bytes ~= 8MB, but only combos
actually used get built. Add LRU eviction keyed on (face, size) if it becomes a problem -
measure before adding it.

**Built:** `MapRender.Shared/Text/GlyphMask.cs`, `IGlyphRasterizer.cs`, `GlyphAtlas.cs` exactly
as sketched above (`GlyphAtlas` is a plain uncached-eviction Dictionary, per the memory note).
`MapyCzWpClientRT/Platform/DirectWriteGlyphRasterizer.cs` implements `IGlyphRasterizer` -
productionized shape of the S9 spike (same Factory/FontFile/FontFace/GlyphRun/GlyphRunAnalysis
pipeline, Cleartype3x1+Natural, confirmed on-device: 9.1-9.5/9.7 all PASS), with a real
face-name -> bundled-TTF table for all 6 real faces and a logged-once substitution fallback
(`Liberation Sans Narrow Bold`, the dominant real face) for any face name it doesn't recognize.

## Stage 2 — mask blitting

**New:** `MapRender.Shared/Raster/MaskBlitter.cs`

`SpriteBlitter` already does rotated, alpha-blended blits via inverse-transform sampling with a
`center` + `rotationRadians` - exactly the curved-glyph placement model - but it samples an RGBA
`SpriteImage`. Needed here is the same math over an **alpha-only mask tinted with a color**:

```csharp
public static void BlitMask(PixelBuffer target, GlyphMask mask, Vec2 center,
                            float rotationRadians, uint colorArgb)
```

**Use bilinear sampling, not `SpriteBlitter`'s nearest-neighbor.** Nearest-neighbor is fine for
map icons but visibly rough on rotated small text, and curved labels are rotated by definition.
The alternative - baking rotation into the atlas via `GlyphRunAnalysis`'s transform, keyed by
quantized angle - multiplies atlas memory by the bucket count and is not worth it.

**Halo:** keep the N-offset-copies technique, but note it is now *cheap* - it is N memory blits
of a cached mask, not N XAML elements with layout. If it still shows up in profiling, the better
fix is a **dilated halo mask** cached alongside the fill mask (one extra atlas entry per glyph,
one blit instead of N).

**Built:** `MapRender.Shared/Raster/MaskBlitter.cs` - `BlitMask(PixelBuffer, GlyphMask, Vec2
center, float rotationRadians, uint colorArgb)`, bilinear (not nearest-neighbor, per the note
above), same inverse-transform-sampling shape as `SpriteBlitter.Blit` (reused deliberately).
`LabelModule.AppendGlyphCommands` keeps the N-offset-copies halo technique exactly as planned -
implemented as N extra `GlyphBlitCommand`s per glyph, not a separate halo code path in the
blitter/surface itself. The dilated-halo-mask optimization is NOT built - not yet shown to be
needed, per the note above ("if it still shows up in profiling").

## Stage 3 — `LabelSurface`: one bitmap, off the UI thread

**New:** `MapyCzWpClientRT/Modules/Labels/LabelSurface.cs`

- A `PixelBuffer` sized to viewport + overscan, and a `WriteableBitmap` shown by **one `Image`**
  in the `PointLabels` band.
- **Anchored to a map-pixel origin**, not to the viewport - this is what makes Stage 5 possible
  later. Record the origin the surface was rasterized for, exactly as `LabelModule` already
  records `_builtStartX/_builtStartY`.
- On rebuild: collision arbitration stays where it is (it is already fast: `sort=0ms`,
  `arbitrate=~100ms` and that is mostly SAT over ~8000 glyph boxes, a separate concern), then
  **rasterize on a background thread** via `IBackgroundRunner` and marshal only the final
  `WriteableBitmap` pixel upload back to the UI thread.
- Keep the existing **off-tree buffer swap** discipline: the old surface stays visible until the
  new one is fully rasterized, then swaps in one step. That fix (already made for the XAML path)
  is what removed the "text disappears and reappears slowly" flicker - do not regress it.

`LabelModule` changes: curved labels stop producing `Pending.Glyphs` -> `TextBlock`s and instead
produce blit commands against the surface. Point labels keep their current XAML path this stage
(per the scope decision), so both coexist in the same band - the `Image` sits below the point
labels' `TextBlock`s, which is the correct z-order anyway.

**Memory check:** a 960x1280 surface is ~4.9MB as `int[]` plus ~4.9MB for the `WriteableBitmap`.
Against a real device's ~150-180MB cap (not the emulator's inflated 815MB - see
`PHONE-SPIKE-RESULTS.md` S5) that is affordable but not free, and it is *on top of* the tile
bitmaps. **Measure it on hardware before assuming it fits.**

**Built:** `MapyCzWpClientRT/Modules/Labels/LabelSurface.cs` - one `Image` (`Visual`), added to
`LabelModule`'s canvas once and never removed, only its `Source` swaps. `Rebuild(width, height,
originX, originY, commands, atlas, background, ui, log, moduleId, onComplete)` runs the whole
rasterization loop (`GlyphAtlas.Get` + `MaskBlitter.BlitMask` per command) inside
`IBackgroundRunner.Run` - genuinely off the UI thread, per Stage 0's 9.6 confirmation that
DirectWrite objects are usable there. Only the final `WriteableBitmap` construction + pixel
upload + `Canvas.SetLeft/Top` happens back on the UI thread via `IDispatcher`. A `_generation`
counter discards a stale rebuild's result if a newer one already landed. Off-tree-swap discipline
is naturally satisfied: the old `WriteableBitmap` stays on `Visual.Source` for the whole
background rasterization pass, replaced only in the single `UploadToUi` step.
`(originX, originY)` is the same overscanned rect (`-drawMargin, -drawMargin`,
`viewportSize + 2*drawMargin`) `LabelModule` already culls curved candidates against for
drawing - anchoring the surface to that rect, not the raw viewport, is what Stage 5 will need.

## Stage 4 — retire the old path for curved text, and re-measure

- Delete curved-label `TextBlock` construction, `AddGlyphTextBlock`, and the per-glyph
  `HalfWidth/HalfHeight` plumbing that only existed to position those elements.
- Re-check whether `BitmapCache` on the label canvas is still wanted. With curved text off the
  visual tree, the remaining element count is only point labels (~5 each), and `BitmapCache` has
  its own re-rasterization cost when content changes - it may now be a net loss.
- Update the perf log: `elems` should be replaced by a rasterization-time / blit-count metric.
- **Expected outcome to verify, not assume:** `elems` ~4700 -> ~700 (point labels only), rebuild
  draw time dominated by rasterization off-thread rather than UI-thread element construction,
  and pan framerate limited by tile compositing rather than label compositing.

**Built:** the old curved-label `TextBlock` path is fully deleted, not kept alongside as a
fallback - `DrawCurved`/`AddGlyphTextBlock` and `GlyphPlacement.HalfWidth/HalfHeight` are gone;
`GlyphPlacement.Ch` is now a plain `char`. `LabelModule.Rebuild` now splits accepted, viewport-
culled candidates into `visiblePoints` (unchanged chunked `TextBlock` path) and `glyphCommands`
(new: `AppendGlyphCommands` -> `LabelSurface.Rebuild`) - curved labels never enter the chunked
draw queue at all any more. The perf log gained a second, async line
(`"curved raster (async): ...ms instances=N glyphCmds=N blits=N atlasCached=N"`) logged when the
background rasterization completes, separate from the sync-part line's now point-only `elems`
count. `BitmapCache` on the label canvas was left in place rather than removed - explicitly
flagged in code as needing the re-measurement this stage's own bullet calls for, not yet done
(no device run to measure against). **None of the "expected outcome" numbers above have been
measured yet - this stage compiles and is architecturally complete, but is unverified beyond
that.**

## Stage 5 (later) — incremental / scrolling surface

Only once Stages 0-4 are proven and measured. The surface is already anchored in map space, so:

- On pan, compute the overlap between the old and new surface rects.
- `Array.Copy` the overlapping pixels to their new offset within the buffer.
- Rasterize **only the newly exposed strips** (at most an L-shaped region), not the whole surface.
- Re-arbitrate collisions for the full candidate set as now - collision results must stay
  viewport-independent or labels flicker as rivals move on and off screen (this is why the
  current code arbitrates over the whole overscanned set and culls only at draw time).

The subtlety to get right: a label straddling the boundary between copied and newly-rasterized
regions must not be drawn twice or clipped. Simplest correct rule is to rasterize any label whose
bounds intersect the exposed strip, and to clear that strip before drawing into it.

---

## Verification

- **Stage 0:** S9 sub-checks pass on the emulator, results recorded in `PHONE-SPIKE-RESULTS.md`
  including the antialiasing comparison (9.5) and the off-thread result (9.6).
- **Stage 1-2:** a unit-ish check via `Br4Decoder.exe` or `MapRender.TestApp` if practical -
  rasterize a known string, dump the mask to PNG, eyeball it. Desktop-first debugging is this
  project's established method and applies here too, though note the desktop host would need its
  own `IGlyphRasterizer` (WPF/GDI+) since DirectWrite-via-SharpDX is the phone implementation.
- **Stage 3:** curved labels visibly render along roads, correct orientation, correct halo,
  matching what the XAML path produced - compare screenshots before/after on the same view.
- **Stage 4:** perf log shows the expected drop; pan over already-rendered area is smooth.
- **Real hardware:** everything above is emulator-only until run on a device, same caveat that
  applies to every other spike result in this project.
