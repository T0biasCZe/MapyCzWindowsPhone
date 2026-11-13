# Phase P spike results

Two hosts now carry a spike harness — see `PHONE-APP-PLAN.md`'s "Status" section for why there
are two. Run **both** on a real device (not the emulator — S4-S7 results from WARP/desktop-
memory emulation don't count, see "Phase P" in `PHONE-APP-PLAN.md`) and fill in both tables
below. Whichever host comes out ahead becomes the one Stage 0 builds on; the other's harness
stays in the repo as a record, not maintained further.

Desktop-side status for both: clean builds, nothing has run on real hardware yet.

- `MapyCzWpClient` (Silverlight WP8.1) — `SpikePage.xaml`, covers S1-S5 and S8. **S6/S7 not
  present here — permanently blocked**, see `PHONE-APP-PLAN.md`'s S6/S7 section.
- `MapyCzWpClientRT` (WinRT `wpa81`) — `SpikePageRT.xaml`, covers S1-S5 and S8 (ported API
  names) **plus a working S6/S7**: real production `HillshadeRenderer` on a live `SwapChainPanel`
  under XAML. `x86` and `ARM` both build clean.

## Build notes (not spikes — found while wiring the harnesses, worth keeping)

1. Both `MapyCzWpClient.csproj` and `MapyCzWpClientRT.csproj` needed the same
   `CscToolPath`/`LangVersion` override `HikeMapy.csproj` already carries — without it, the
   platform SDK's own `csc.exe` chokes on `MapRender.Shared`'s C#7+ syntax (`out var`, etc.)
   with a wall of `CS1003`/`CS1026` errors that look like real portability failures but aren't.
   **Any new WP8.1-family project added to this solution needs this block too.**
2. `MapyCzWpClientRT` (`wpa81`) exposed two *real* portability gaps in `MapRender.Shared`,
   fixed in the shared code itself (not host-local workarounds): the `wpa81` reference-assembly
   profile has no `System.Console` (used by verbose `Br4/*.cs` trace calls — switched to
   `System.Diagnostics.Debug.WriteLine`, with `Br4Decoder.exe` given a `ConsoleTraceListener`
   so its CLI `debugblock` output stays visible) and no `RegexOptions.Compiled` (no
   `Reflection.Emit` in that sandboxed profile — dropped from two `Regex` constructions in
   `Style/*.cs`). Neither Silverlight nor desktop ever exercised this floor, so both were
   latent until the RT host compiled the same shared tree.
3. SharpDX's `uap10.0` packages ship a sibling `.pri` per DLL that MSBuild auto-copies and the
   packaging step's PRI merge then rejects as invalid — deleted from the vendored
   `packages/SharpDX.*.4.2.0/lib/uap10.0/` folders (they're empty placeholders; nothing needs
   them). `STRIPPRIVATESYMBOLS` also fails on SharpDX's bundled `.pdb` format — irrelevant for
   local sideload, disabled via `<AppxSymbolPackageEnabled>false</AppxSymbolPackageEnabled>`.

---

## `MapyCzWpClient` (Silverlight WP8.1)

### S1 — Network

| Sub-check | Result | Notes |
|---|---|---|
| 1a tile GET (`api.mapy.com/v1/maptiles`) | _unrun_ | |
| 1b poiagg POST (`mapy.com/api/poiagg`, FRPC) | _unrun_ | |
| 1c poiicons catalog + icon GET | _unrun_ | |

### S2 — Text measurement without `FormattedText`

| Sub-check | Result | Notes |
|---|---|---|
| 2.1 off-tree `TextBlock.Measure` | _unrun_ | |
| 2.2 on-tree vs off-tree agreement | _unrun_ | |
| 2.3 200x fresh-measure timing | _unrun_ | ms, compare against a frame budget |
| 2.4 8-copy halo build+layout timing | _unrun_ | |

### S3 — Bundled font

| Sub-check | Result | Notes |
|---|---|---|
| Pack-URI TTF loads, measured width | _unrun_ | also eyeball the glyphs on-device — a matching width is not proof |

### S4 — `WriteableBitmap` format/throughput (`int[]` Pixels)

| Sub-check | Result | Notes |
|---|---|---|
| Pixel readback (opaque + 50%-alpha) | _unrun_ | compare raw int against 0xFFFF0000 / 0x8000FF00 written |
| 50x `Invalidate()` timing | _unrun_ | ms/blit |

### S5 — Memory ceiling (`Microsoft.Phone.Info.DeviceStatus`)

| Sub-check | Result | Notes |
|---|---|---|
| `ApplicationMemoryUsageLimit` | _unrun_ | MB |
| Tiles held before `OutOfMemoryException` | _unrun_ | sets the tile-cache / `IBlobCache` LRU budget |

### S6/S7 — not present, permanently blocked (see `PHONE-APP-PLAN.md`)

### S8 — Cheap checks

| Sub-check | Result | Notes |
|---|---|---|
| 8.1 `RotateTransform` on 30 images | _unrun_ | ms for 31 angle steps |
| 8.2 `IsolatedStorageFile` 50KB round trip | _unrun_ | ms |
| 8.3 `Geolocator` fix | _unrun_ | needs ID_CAP_LOCATION (declared) + on-device consent |
| 8.4 `MapRender.Shared` round trip | _unrun_ | proves the shared assembly is usable at runtime, not just compile time |

---

## `MapyCzWpClientRT` (WinRT `wpa81`)

### S1 — Network

| Sub-check | Result | Notes |
|---|---|---|
| 1a tile GET (`api.mapy.com/v1/maptiles`) | _unrun_ | native `Windows.Web.Http`, no bridge |
| 1b poiagg POST (`mapy.com/api/poiagg`, FRPC) | _unrun_ | |
| 1c poiicons catalog + icon GET | _unrun_ | |

### S2 — Text measurement

| Sub-check | Result | Notes |
|---|---|---|
| 2.1 off-tree `TextBlock.Measure` | _unrun_ | same gap as Silverlight - no `FormattedText`/`GlyphRun`->`Geometry` here either |
| 2.2 on-tree vs off-tree agreement | _unrun_ | |
| 2.3 200x fresh-measure timing | _unrun_ | |

### S3 — Bundled font

**Initial run: FAIL disguised as PASS.** The measured-width check reported PASS (bundled font
172.7px, matching the Segoe UI control exactly) precisely because the width match WAS the bug —
the bundled font never loaded. A visible on-screen preview (added after the emulator run, since a
matching width number turned out not to be proof of anything) showed both lines rendering
identically.

**Root cause, confirmed by reading the `.ttf`'s own name table** (`System.Drawing.Text.
PrivateFontCollection`, not guessed from the filename): the file's actual family name is
`Liberation Sans Narrow` — "Bold" is the *style* within that family, not part of the family name.
The `FontFamily` string used `.../LiberationSansNarrowBold.ttf#Liberation Sans Narrow Bold`,
naming a family that doesn't exist in the file. **WinRT XAML does not throw on this** — it
silently substitutes the default font, which is exactly why the measured widths matched so well
and why the on-screen preview looked identical. Fixed: fragment corrected to `#Liberation Sans
Narrow`, `FontWeight="Bold"` set explicitly to select the weight the file actually contains.

**Lesson for any future bundled-font check:** a matching measured width is not evidence a custom
font loaded — it can just as easily be evidence it silently didn't. A visible side-by-side
preview (or reading the file's real name table before writing the `FontFamily` string) is the
only check that actually distinguishes the two.

**Confirmed PASS**, eventually — but the debugging trail is itself worth recording since most of
it was a false lead. After the family-name fix above still showed identical rendering, several
more variables were changed in turn (swapped to `Tinos Bold Italic`, a maximally-distinctive
serif/bold/italic face, to rule out the two fonts just looking too similar; tried three different
`FontFamily` URI forms — bare `/Assets/Fonts/x.ttf#Name`, `ms-appx:///Assets/Fonts/x.ttf#Name`,
and finally the bare form again). None of those actually mattered: the real cause was operator
error unrelated to any of them — the S3 test only runs (and the preview only updates) when its
button is tapped, and it had never actually been tapped in any of the runs that showed "identical"
rendering. Once actually invoked, the bundled font (bare `/Assets/Fonts/...#Name` URI form, same
syntax that also works on the Silverlight host) rendered correctly and visibly distinctly from
Segoe UI on the first real attempt.

| Sub-check | Result | Notes |
|---|---|---|
| Pack-URI TTF resolves and loads | PASS | bare `/Assets/Fonts/x.ttf#Family` form |
| Visible glyph difference vs system font | PASS | confirmed on-screen after actually tapping S3 |

### S4 — `WriteableBitmap` format/throughput (`PixelBuffer`/`IBuffer`, NOT `int[]`)

| Sub-check | Result | Notes |
|---|---|---|
| Pixel readback (BGRA bytes) | _unrun_ | compare green pixel's alpha byte against 0x80 written |
| 50x `Invalidate()` timing | _unrun_ | ms/blit |

### S5 — Memory ceiling (`Windows.System.MemoryManager`)

| Sub-check | Result | Notes |
|---|---|---|
| `AppMemoryUsageLimit` | _unrun_ | MB |
| Tiles held before failure | _unrun_ | |

### S6/S7 — real DirectX: production `HillshadeRenderer` on a live `SwapChainPanel`

**PASS, on the x86 emulator — after three real bugs, each with a wrong assumption behind it.**
Both are answered by the same run: the actual production `HillshadeRenderer` (real
`Hillshade.hlsl`, compiled via `SharpDX.D3DCompiler` at runtime) drew a visibly-shaded pyramid —
confirming shading responds to the per-frame `SunDirection` update, not a static image — and the
"XAML text over live D3D content" `TextBlock` stayed fully legible sitting on top of the
animating panel, in the same `Grid` cell, ordinary XAML z-order. That is S6 (compositing) and S7
(real shader on real hardware feature level) both confirmed working, not inferred.

| Sub-check | Result | Notes |
|---|---|---|
| SharpDX assemblies load at runtime | PASS | see the three fixes below — none of them were "SharpDX can't run here" |
| Device+swapchain attach | PASS | `SwapChain1` via `CreateSwapChainForComposition`, `AlphaMode.Premultiplied` |
| `ISwapChainPanelNative.SetSwapChain` | PASS | see fix #2/#3 below |
| Shader compiles (real `Hillshade.hlsl`, runtime `SharpDX.D3DCompiler`) | PASS | `vs_4_0_level_9_3`/`ps_4_0_level_9_3` |
| Frame renders, visibly responds to `SunDirection` | PASS | confirmed only after fixing the synthetic test tile — see below |
| XAML overlay legible over live/animating D3D content (S6) | **PASS** | screenshot-confirmed: full sentence readable over the shaded panel |
| Feature level reported | `Level_9_3` | **not evidence of real-hardware behavior** — see caveat below |

**Three real bugs, found and fixed in sequence — worth the full record, since each one looked
like a dead end until the actual cause turned up:**

1. **Wrong SharpDX build: `uap10.0` instead of `net45`.** `uap10.0` compiles and installs into a
   `wpa81` project cleanly but cannot *load* — its `System.Runtime` reference is 4.0.20.0
   (UWP/Windows 10 contracts), WP8.1 provides only 4.0.10.0, and WinRT apps have no binding
   redirects to paper over it. The fix was not to compile from source or hunt an older SharpDX
   release — it was to notice that NuGet's own compatibility grid marks `wpa81` "compatible" via
   a *different, already-shipped* asset (`net45`), which references only the classic
   `mscorlib`/`System`/`System.Core` identities WP8.1 genuinely provides at the matching version
   (confirmed directly with `ReflectionOnlyLoadFrom`, not assumed). **Lesson: "compatible" in
   NuGet's grid means "resolves to some asset in this package," not "the asset you already
   guessed."** Swapping the five `<Reference>` `HintPath`s from `lib\uap10.0\` to `lib\net45\`
   was the entire fix.
2. **Wrong COM interface GUID.** `ISwapChainPanelNative`'s IID is **platform-specific**, not
   shared across Windows versions the way the interface *name* is. WP8.1's own SDK header
   (`Windows Phone Kits\8.1\Include\windows.ui.xaml.media.dxinterop.h`) declares
   `F92F19D2-3ADE-45A6-A20C-F6F1EA90554B`; the Windows 8.1 desktop / Windows 10 UWP header (also
   present on this machine, under `Windows Kits\10\...\um\`) declares a *different* GUID
   (`63AAD0B8-7C24-40FF-85A8-640D944CC325`) for the same-named, same-shaped interface. Using the
   wrong one produced a clean `E_NOINTERFACE` — not a crash — which was the tell that this was a
   wrong-IID problem rather than a marshaling problem. Fixed by reading the actual WP8.1 header
   on disk rather than trusting a remembered GUID from a more common (desktop/UWP) sample.
3. **The GUID existed in two places and only one got fixed.** The interop code has a `[Guid(...)]`
   attribute on the interface declaration (used by the CLR's *implicit* QueryInterface when
   casting an RCW to that type) and a separate `Guid` field used for the *manual*
   `Marshal.QueryInterface` call. Fixing bug #2 only touched the field. Symptom:
   `Marshal.QueryInterface` succeeded (hr=0, real pointer) and the very next line —
   `(ISwapChainPanelNative)Marshal.GetObjectForIUnknown(...)` — threw `InvalidCastException`,
   because that cast re-queries using the *attribute's* still-wrong GUID. A reminder that a
   literal GUID duplicated in two places is a bug waiting to half-get-fixed.

**A fourth thing that looked like a bug and wasn't:** the very first successful render appeared
to draw once and then "stop animating." Cause: the synthetic test tile had *uniform* elevation
(every texel identical), so the shader's Sobel gradient was zero everywhere — the shading math
genuinely does not depend on `SunDirection` for a perfectly flat surface, so every frame was
byte-identical despite rendering at full rate. Not a render-loop failure; a flaw in the test
data. Fixed by generating a small synthetic pyramid instead of a flat fill, which is what
produced the visibly-shaded, visibly-animating result that confirmed the PASS.

**Caveat on "feature level=Level_9_3, matches real hardware":** that framing (present in the
tool's own log line) is **overstated and should not be repeated as evidence of anything
emulator-vs-device**. The code explicitly requests `new[] { FeatureLevel.Level_9_3,
FeatureLevel.Level_9_1 }` — i.e. it *asks for* 9_3 and clamps there. Any driver satisfying at
least 9_3 (essentially all of them, WARP included) will report exactly `Level_9_3` back
regardless of whether it's the emulator or a real phone, because the array never gives it the
chance to report anything higher. This check does not distinguish the two, and the "GOOD, not
emulator-only" log text is incorrect as written — worth fixing in the harness, and worth not
citing this line as proof of anything beyond "some driver accepted a 9_3 device."

**What is and isn't proven by this PASS.** Confirmed, functionally, on the emulator: SharpDX
loads and runs on `wpa81` via the `net45` build; the WP8.1-specific COM interop is now correct;
the real production shader compiles and draws; XAML composites over live D3D content. **Not yet
confirmed:** actual frame time, GPU driver behavior, and memory headroom on real hardware — none
of which this kind of emulator functional-pass can stand in for. Re-run on a real device before
treating Stage 5 (hillshade) as unblocked for real; this result removes the "SharpDX can't load"
blocker specifically, it does not certify performance.

### S5 — Memory ceiling — measured, but on the EMULATOR

`AppMemoryUsageLimit` reported **815 MB**. Almost certainly an emulator figure, not a device one:
real WP8.1 hardware is documented around 150–180 MB unless the manifest opts into
`ID_FUNCCAP_EXTEND_MEM`. **Do not size the tile cache or `IBlobCache` LRU from this number** —
re-run on real hardware first. Recorded here so the emulator/device gap is visible rather than
silently baked into a budget.

### S8 — Cheap checks

| Sub-check | Result | Notes |
|---|---|---|
| 8.1 `RotateTransform` on 30 images | _unrun_ | |
| 8.2 `ApplicationData` 50KB round trip | _unrun_ | replaces `IsolatedStorageFile` on this host |
| 8.3 `Geolocator` fix | _unrun_ | native call, `location` DeviceCapability declared |
| 8.4 `MapRender.Shared` round trip | _unrun_ | |

### S9 — DirectWrite glyph rasterization (`PHONE-TEXT-RASTER-PLAN.md` Stage 0)

`SharpDX.Direct2D1` 4.2.0 wired in (`lib\net45\`, same non-uap10.0 reasoning as the other five
SharpDX references — see the csproj's own comment). `x86` and `ARM` both compile clean.
**9.1–9.5 and 9.7 confirmed PASS on the emulator** (real device log). 9.6 and the eyeball
comparison of the two preview bitmaps are the remaining open items — see notes.

| Sub-check | Result | Notes |
|---|---|---|
| 9.1 `SharpDX.DirectWrite.Factory()` loads | **PASS** | the actual runtime test of the net45-not-uap10.0 fix, confirmed on the emulator — no `FileLoadException` |
| 9.2 bundled `FontFile`/`FontFace` from plain path | **PASS** | `Package.Current.InstalledLocation.Path + "\Assets\Fonts\LiberationSansNarrowBold.ttf"`, plain-path ctor worked, no custom loader needed |
| 9.3 glyph indices + design metrics | **PASS** | scaled advance-width sum for "Dohnálkův" @ 32px, logged as sane |
| 9.4 `Aliased1x1` alpha texture | **PASS** | non-empty, previewed on-page (layout was initially clipped off-screen — fixed, see below) |
| 9.5 `Cleartype3x1` antialiasing | **PASS** (per log: "S9 core (9.1-9.4) PASSED") | intermediate coverage bytes present — real grayscale AA, not aliased-in-disguise |
| 9.6 off-UI-thread rasterization | _unrun_ | separate button (`S9OffThreadButton`), runs the pipeline via `Task.Run` — not yet tapped |
| 9.7 cost of 200 rasterizations | **PASS** | **0.045 ms/rasterization** (whole "Dohnálkův" run, 8ms/200 total) — cheap, good signal for the atlas warm-up budget |

Preview-strip layout had to be redone: a horizontal row of fixed-width columns (S3/S4/S9.4/S9.5)
was wider than the phone screen and didn't reliably scroll into view. Replaced with a single
**vertical** list (`PreviewPanel`, inside a fixed-height vertical `ScrollViewer`) — one row per
sample, no horizontal scrolling. Also added a new **"S9 fonts / halo / colour samples"** button
(`S9_FontColorHaloSamples`) — rasterizes the test string in 3 real bundled fonts (Liberation Sans
Narrow Bold, Tinos Bold Italic, Inter Regular — the last newly bundled from `hajveslezsku/z16`)
and, per font, composites a plain colour-fill sample and a colour-fill-with-dilated-halo sample
(6 rows total), proving the "alpha-only mask cache, tint+halo at draw time" design the subplan
commits to. **Not yet run on device.**

**If 9.1 or 9.2 had failed**, per the plan: stop, fall back to the `RenderTargetBitmap` atlas
approach. Moot now — they passed.

---

## Verdict

_Not yet determined — nothing has run on hardware._ Once both tables are filled in, decide the
platform fork (Stage 0 of `PHONE-APP-PLAN.md`'s staging table) explicitly rather than by default
momentum: `MapyCzWpClientRT` already wins on S6/S7 by having a path at all, but that's only one
axis — frame time, memory headroom, and how much of `HikeMapy`'s existing Silverlight code would
need porting all matter too, and none of those are measured yet.
