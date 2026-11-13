# Plan: persist label candidates to disk alongside cached tile pixels

## Problem

A `DiskTileCache` hit currently saves almost nothing. `RendererModule.RenderTileAsync` (~line 906)
reads the cached pixels, then **still calls `TileRenderer.Render` in full**, only swapping in a
`NullTileDrawSink` so Fill/Stroke no-op. Everything else still runs, per tile, every launch:

| Work still done on a "cache hit" | Cost |
|---|---|
| `Tile/Store` - `GetBr4Bytes()` x 1-4 cover tiles | disk, **or a live HTTP GET** if `SourceTileDiskCache` missed/expired |
| `Tile/Parse` - `Br4Tile.Load()` full binary decode | real CPU, per cover tile |
| feature grouping into `byType` dictionaries | allocation-heavy |
| `Tile/Raster/Background` | **fetch + full PNG decode + ~147k-pixel blit**, all discarded |
| `DrawFeatures` per symbolizer entry | full geometry walk + label-candidate building |

Measured on device: **~1.5s per tile even at a 40/40 disk hit rate**, against ~10-15ms for the RLE
read itself (S10/S11 spike numbers). Labels *render* separately (`LabelModule`), but label
**candidate extraction** is fused into the rasterizer - `TileRenderer.Render` emits pixels and
`out labels` in one pass, and `DisplayTile` is sequenced after that whole call returns.

**The fix**: cache the label candidates too, so a hit skips `TileRenderer.Render` entirely.

## Why this is safe (established, not assumed)

1. **`hasData` is provably true on a hit.** `DiskTileCache.Save` is only ever called
   `if (hasData && !fromDisk)` (RendererModule ~line 1017), so a tile in the cache is by
   construction a tile that had data. Nothing needs `Render` to re-derive it.
2. **The cached candidates are pre-assembly and stable.** `_labelCache` holds the raw list straight
   out of `TileRenderer.Render`. `LineAssembler.Assemble` runs downstream in `LabelModule` and
   **returns new candidates** ("passes through unchanged, just copied into a fresh candidate") -
   it never mutates its inputs. So `PartVertexStarts` is **always null** at cache time and never
   needs serializing.
3. **Call surface is tiny.** `DiskTileCache.TryLoad` and `.Save` have exactly **one call site each**
   (`RendererModule` 906 / 1017). `ClearAll` (SettingsPage x2) and `GetStats` (x1) are unaffected
   by a format change.

## Measured size (real data, not estimated)

`Br4Decoder.exe labeltest` over 20 real z16 tiles:

- **8.25 labels per tile** avg (165 total)
- **145 of 165 (88%) are Line kind** - these carry polylines
- polyline points: avg **31.5** per line label, **max 149** (4,569 total)

At 8 bytes/`Vec2`: ~1.8 KB polyline + ~110 B/label scalars+strings = **~2.7 KB per tile**.
**500 tiles ~= 1.4 MB**, against ~28 MB for the pixels themselves (384^2 x 3B x ~12.9% RLE
~= 57 KB/tile). **~5% overhead - negligible.**

## Design

### 1. `MapRender.Shared/Label/LabelCandidateCodec.cs` (new)

Binary `Write(List<LabelCandidate>) -> byte[]` / `Read(byte[], offset, count) -> List<LabelCandidate>`.
All 20 fields are plain data. Handle explicitly:

- **null strings** (`Text`, `FaceName`, and the three alignment fields can all be null) - length-prefix
  with a -1 / 0xFF sentinel for null vs empty.
- **`HaloFill` is `uint?`** - one presence byte then the value.
- **`Polyline` is null for Point kind** - count-prefix, 0/-1 for null.
- **`PartVertexStarts`: skip entirely.** Always null at this stage (see Safety #2). Write nothing,
  read back as null. Document why, so a future reader doesn't think it was forgotten.
- **`Kind`** as one byte.

**No string table in v1.** `FaceName` ("Inter Bold Italic") and the alignment strings repeat on
nearly every label, so a per-file table would cut most of the non-polyline bytes - but polylines are
~70% of the payload anyway, and 1.4 MB total is already negligible. Add it later only if real file
sizes justify it.

### 2. Extend `DiskTileCache`'s file format (not a second cache)

**One file, not two.** A separately-keyed labels file could drift out of sync with the pixels file
(pixels present, labels missing) - a whole "half-cached tile" bug class. One file is atomically
consistent: a tile is either fully cached or not.

New `.tile` layout:

```
[0]      magic/version byte  (e.g. 0x02 - see "self-healing" below)
[1..4]   int32 rleByteCount
[5..]    RLE pixel bytes     (rleByteCount bytes, exactly as today)
[..end]  label blob          (LabelCandidateCodec output; may be zero-length)
```

**Critical detail:** `SimpleRlePixelCodec.Decode(encoded, pixelCount)` loops
`while (i < encoded.Length)` - it consumes the *entire* array and does **not** tolerate trailing
bytes. So the explicit `rleByteCount` is mandatory, and Decode needs an
**`Decode(byte[] encoded, int offset, int count, int pixelCount)` overload** to read the slice
without copying it out first. **Keep the existing 2-arg overload** - `SpikePageRT`'s S10/S11
benchmarks still call it.

**Self-healing, no migration.** `TryLoad` already treats a decode failure as a miss ("corrupt or
stale-format file -> treat as a miss"), so the ~219 existing old-format files just miss once, get
re-rendered, and get rewritten in the new format. Nothing to migrate or clear. The version byte makes
that deterministic rather than accidental: an unrecognized first byte -> treat as a miss immediately.

### 3. `DiskTileCache` signature changes

```csharp
// was: int[] TryLoad(int z, int x, int y, double scale, int expectedTileSize)
public static int[] TryLoad(int z, int x, int y, double scale, int expectedTileSize,
                            out List<LabelCandidate> labels)

// was: void Save(int z, int x, int y, double scale, int[] pixels)
public static void Save(int z, int x, int y, double scale, int[] pixels,
                        List<LabelCandidate> labels)
```

`labels` comes back null on a miss, and on a hit of an old-format file (shouldn't happen given the
version byte rejects those outright, but the caller must tolerate it - see step 4's guard).

`GetStats`/`ClearAll`/eviction/`_reading` race-guard/hit-miss stats logging all unchanged.

### 4. `RendererModule.RenderTileAsync` - skip `Render` entirely on a full hit

```csharp
List<LabelCandidate> diskLabels;
int[] diskPixels = DiskTileCache.TryLoad(z, x, y, scale, tileSize, out diskLabels);
bool fromDisk = diskPixels != null;
bool fullHit  = fromDisk && diskLabels != null;   // pixels AND labels

if (fullHit)
{
    pixels   = diskPixels;
    labels   = diskLabels;
    hasData  = true;          // provably safe - see Safety #1
    // NO TileRenderer.Render call at all
}
else { ...existing path, unchanged... }
```

This is where the entire 1.5s goes: no source `.br4` fetch (**no network**), no Br4 parse, no
raster-background fetch/decode/blit, no feature walk. The `_tileStore` isn't touched at all.

Keep the `fromDisk && !fullHit` case on the existing `NullTileDrawSink` path so a pixels-only file
(old format, or a future partial write) still works rather than being a hard miss.

Counters: split `Tile.DiskCacheHit` into `Tile.DiskCacheFullHit` / `Tile.DiskCachePixelsOnlyHit` so
the perf report shows which path is actually being taken.

## Ordering

1. `SimpleRlePixelCodec.Decode` offset/count overload (tiny, no behaviour change to the existing one).
2. `LabelCandidateCodec` + a round-trip test via a new `Br4Decoder.exe labelcodectest <z> <x> <y>`
   command - render a real tile through `labeltest`'s existing path, write, read back, assert every
   field matches. **Do this before touching the cache** - a silent codec bug would look exactly like
   "labels randomly wrong/missing", which is miserable to debug on-device.
3. `DiskTileCache` format + signatures.
4. `RendererModule` wiring + counters.
5. Device-verify: cold launch over previously-cached area. Expect `[DiskTileCache] N/N hit`, a
   `Tile.DiskCacheFullHit` count matching it, and per-tile time collapsing from ~1.5s toward the
   ~10-15ms RLE read (plus WriteableBitmap upload).

## RESULT (implemented + device-verified 2026-09-11)

All five steps done. Verified on the real 1020 with two consecutive cold launches over the same
area - `MapyCzWpClientRT/perftests/l1020perflog17.txt` (repopulation) and `l1020perflog18.txt`
(the payoff):

| | log17 - repopulate | log18 - full hits |
|---|---|---|
| disk-cache outcome | `Tile.DiskCacheMiss` x30 | **`Tile.DiskCacheFullHit` x30** (2+4+24) |
| `Tile/Render (total)` | 47,632ms / 30 tiles = **1588ms/tile** | **bucket absent entirely** |
| `Tile/Upload` | - | 371ms / 30 = **12.4ms/tile** |
| tiles per 5s window | ~8 | **24** |

**1588ms -> 12.4ms per tile (~128x)**, inside the 10-15ms band the S10/S11 spikes predicted. The
1588ms figure independently reproduces the "~1.5s per tile even at a 40/40 hit rate" symptom that
started this, so the two logs are a genuine before/after of the same work.

`Tile/Store`, `Tile/Parse`, `Tile/Raster/*`, `Tile/Crop` and every `Gpu/*` tile bucket are gone
from log18 - the render path isn't running at all on a hit, which was the point.

**Labels verified intact, not silently dropped** (the failure mode the codec test was written to
catch early): `Tile.LabelsFound` 1328/24 = 55 per tile vs log17's 43-75 per tile, and the
render-side counters match - `Labels.Visible.Point` 202 vs 204, `Labels.Visible.CurvedInst` 106 vs
106, `Labels.Curved.Chains` 116 vs 103.

The one-off repopulation cost is exactly as designed: every pre-v2 file failed the version-byte
check, missed once, and was rewritten. No migration code, no manual cache clear.

### What this promotes to the top of the perf list

With tile rendering out of the way, log18's remaining background cost is dominated by things that
have nothing to do with this change:

- **`Hillshade/Bake (total)` 16,972ms n=8 avg=2122ms max=15392ms** - now by far the largest single
  cost, plus a `Hillshade/Store total=5073ms n=1` outlier. This is the obvious next target.
- **`Labels/Arbitrate` 1323ms** and **`Labels/Curved/Collect` 755ms** at 30 tiles seen - scales
  with the active tile count, so it got *more* visible now that tiles arrive 3x faster.
- Unrelated pre-existing bug seen in log17: three `[MapyHttp] GetBytes failed ... A concurrent or
  interleaved operation changed the state of the object` on `api.mapy.com/poiimg/icon/*`
  (`Poi.IconFetchFailed=3`). Looks like a shared-HttpClient/stream reuse race in the POI icon
  fetch path, not touched here.

## Style staleness: checked, and deliberately NOT handled

The cache key is `z_x_y_scaleTenths` only - nothing about the style. Worth stating why that's fine
rather than leaving it as an unanswered worry:

`MapyCzWpClientRT/Assets/MapData/style.xml` (5.2 MB - the real mapy.cz `map_tourist` style, v17/108,
loaded by `RTTileStore.GetStyleBytes()`) is **bundled static content**. Unlike tiles it is never
fetched live, so it cannot change behind the app's back at runtime - it only changes when someone
edits it in the repo and redeploys. Same for `RTTileStore.TileFormatVersion`.

So stale-after-a-style-change is a **developer-facing** concern only, it **already applies to the
cached pixels today** (nothing new introduced here), and the Settings page's "Vymazat vykreslené
dlaždice" button already clears it. **No version/hash machinery** - it would be cost with no
user-visible benefit. If a style change ever does land, clear the rendered-tile cache once.

## Follow-ups this makes unnecessary (or still worth doing)

- **"Display pixels before extracting labels"** (the other half of the earlier proposal) becomes
  **unnecessary on a full hit** - there's no label pass left to wait for. Still worth doing for the
  *miss* path if initial-load responsiveness matters, but that's a separate change.
- **"Skip `DrawRasterLayer` when the sink is a null sink"** also becomes moot on a full hit (no
  `Render` call at all). It still applies to the `fromDisk && !fullHit` path. Note the trap if that's
  ever done: `rasterDrawn` feeds `hasData`, so naively skipping it would make a purely-raster
  low-zoom tile report `hasData=false` -> `_knownEmpty` -> never displayed.
