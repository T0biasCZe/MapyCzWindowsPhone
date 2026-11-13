# Phone 3D terrain: quadtree LOD + streaming plan

Status 2026-11-12: **research + plan only, nothing implemented.** Follows the working 3D test page
(Settings > "3D terén (test)"): fixed 3x3 z13 block with draped z14 map tiles, plus static z11/z9
rings (154k triangles, 29-32 fps on the Lumia 1020).

Goal (user's request): distant terrain and map at lower quality, sharper as the camera gets closer -
both the map (BR4 data up to its deepest zoom) and the terrain mesh (e.g. zooming onto Chopok's
summit) - loaded asynchronously without black flicker or stalls, and not limited to one fixed area.

---

## 1. Research findings

### 1.1 Terrain (terrain-v1) - which zooms exist, and which carry real detail

Probed at Chopok: every zoom from z7 to z18 returns a 516x516 PNG (512 + 2 px overlap each side).
To tell real data from upsampling, each tile was compared with a bicubic upsample of its parent
(centre registration fits better than corner: residual 0.43 vs 1.15 m at z14).

| zoom | tile size | m per sample | rms residual vs parent | p99 | max | verdict |
|---|---|---|---|---|---|---|
| z13 | 3.21 km | 6.28 | - | - | - | real |
| z14 | 1.61 km | 3.14 | 0.34 m | 1.38 m | 5.5 m | real detail |
| z15 | 803 m | 1.57 | 0.16 m | 0.67 m | 3.8 m | real detail |
| z16 | 402 m | 0.78 | 0.31 m | 1.26 m | 3.9 m | real detail |
| z17 | 201 m | 0.39 | 0.04 m | 0.09 m | 0.11 m | interpolated |
| z18 | 100 m | 0.20 | 0.035 m | 0.09 m | 0.09 m | interpolated |

0.1 m elevation quantisation alone gives 0.029 m rms, so z17 and z18 are just interpolated z16.
**Real terrain detail ends at z16, about 0.8 m per sample, at this location.** File size falls with
zoom (220 KB at z14 down to 46 KB at z18), which is consistent with smoother content.

**Where the data comes from (user, 2026-11-12):**

| Region | Source | Grid | Useful max terrain zoom (around 47-50 deg N) |
|---|---|---|---|
| Czechia, Slovakia | DMR 5G (ČÚZK) / ÚGKK SR national models | about 1 m | **z16** (0.8 m), measured |
| Austria, Poland, Switzerland, Germany, Slovenia, parts of Italy and France | national models | 1-5 m | about z14-z16 (3.1-0.8 m) |
| rest of the world | global model | about 30 m | about **z11** (25 m at 49 deg N; 38 m at the equator) |

So the deepest useful terrain zoom differs by up to 5 levels between neighbouring countries, and a
single tile can straddle a border. Section 2.3 handles this without a country table.

**Measured at 12 sites (2026-11-12, `terrain_world.py`; tile chain z8..z18 per site, each tile vs a
cubic upsample of its parent):**

| Site | Last zoom with real data | m per sample | Class |
|---|---|---|---|
| Czechia (Krkonoše) | z16 | 0.76 | national model, about 1 m |
| Poland (Tatras) | z16 | 0.78 | national model, about 1 m |
| Germany (Bavarian Alps) | z16 | 0.81 | national model, about 1 m |
| France (Mont Blanc) | z16 | 0.83 | national model, about 1 m |
| Austria (Hohe Tauern) | z16 | 0.81 | national model, about 1 m |
| Switzerland (Valais) | z16 | 0.83 | national model, about 1 m |
| Italy (Dolomites) | **z13** | 6.6 | coarser regional model, about 5-10 m |
| USA (Colorado) | **z11** | 29.5 | global model |
| Japan (Alps) | **z11** | 30.6 | global model |
| China (Hunan) | **z11** | 33.3 | global model |
| Thailand (Chiang Mai) | **z11** | 36.2 | global model |
| Spain (Sierra Nevada) | **z11** | 30.5 | global model |

- In the global-model regions the very next zoom (z12) is a pure interpolation: its residual is
  0.029 m rms with a 0.05 m maximum, which is exactly the 0.1 m rounding floor. National models are
  used only in Europe: none of USA (despite 3DEP lidar), Japan (GSI 5 m) or Spain (IGN MDT) shows
  anything finer than the 30 m model.
- Italy (Cortina): z14 is pure interpolation (0.029 / 0.052), so the data ends at z13.
- **The server upsamples with a bicubic a=-0.5 kernel exactly:** z12 matches that prediction to the
  rounding floor, while bilinear leaves 0.3-1.0 m and a=-0.75 / -1.0 leave 0.4-2 m. So the client can
  produce any deeper level itself, bit-for-bit, and never needs to download one.
- **National-model regions have a smoothed level before the detailed one:** z15 is nearly interpolated
  (0.065-0.09 m rms) and z16 jumps back up (0.18-0.31 m). z16 holds the native 1 m data and z15 and
  coarser are generalised. A rule that stops at the first low-looking level would stop one zoom
  early in France and Czechia (z15 rms 0.064 / 0.065).
- **PNG size is useless for detection.** Interpolated global-model z12 tiles are the largest files
  (up to 390 KB), because smooth gradients with rounding noise compress badly. The earlier idea of
  using file size is withdrawn.

For comparison, the current mesh uses 67 m cells (48 per z13 tile), the z11 ring 267 m and the z9
ring 800 m. The heightmap already holds about 10x finer detail than the near mesh shows.

### 1.2 BR4 vector data - which zooms exist

From `style.xml`: display zoom z uses BR4 data grid z-1, for z2..z17; **display z17 to z20 all use
data z16**, the deepest data. Display z18 and above are the same data drawn bigger.

BR4 tile sizes at Chopok (data zoom, tile size, bytes):

| data z | 8 | 9 | 10 | 11 | 12 | 13 | 14 | 15 | 16 |
|---|---|---|---|---|---|---|---|---|---|
| tile | 103 km | 51 km | 26 km | 13 km | 6.4 km | 3.2 km | 1.6 km | 803 m | 402 m |
| bytes | 96 KB | 57 KB | 35 KB | 25 KB | 26 KB | 33 KB | 72 KB | 18 KB | 11 KB |

A tile costs roughly the same bytes at any zoom, but a coarse tile covers 4x the area per level and
carries generalised data (main roads, towns, big forests). **Lower-quality BR data for distant terrain
comes for free:** render the distant map tile at a low display zoom, and the style already picks the
coarse data grid. One z10 tile covers what 256 z14 tiles cover. Render COST per zoom is not measured
yet; only z14 is known (about 2 s per tile cold on the phone, 12 ms from the disk cache).

### 1.3 Current measured numbers (Lumia 1020)
- Near block 43k tris, z11 ring 40k, z9 ring 71k: **29-32 fps** (40-47 fps before the rings).
- Map tile render: about 2 s per tile throughput cold (2 workers), 36 cached tiles in 6 s.
  GPU upload of a 384 px tile with mips: 5-35 ms on the UI thread.
- Terrain tile: 150-360 ms decode, about 200 KB download; z11 and z9 rings: 2-5 s each cold.

### 1.4 Caches will be the first thing streaming breaks
- `SourceTileDiskCache` (BR4 + terrain + raster): **cap 1000 entries and already at 998**, FIFO.
- `DiskTileCache` (rendered tiles): cap 500, LRU.
- Free 3D flying would cycle both and evict the user's 2D-map home area. This is the
  scan-pollution problem in `PHONE-TILE-CACHE-EVICTION-PLAN.md`, made much worse.

---

## 2. Target architecture: one quadtree of web-Mercator tiles

Replace the fixed block, the rings and the stitched `HeightField` with a quadtree whose node is a
tile **(z, x, y)**. Each node owns three things for the same square of ground:
1. **a mesh**: 32x32 cells plus skirts, about 1.3k vertices and 2048 triangles (16-bit indices);
2. **a map texture**: display tile (z, x, y) rendered by the existing TileRenderer + D2D sink and
   disk cache, which by the style's own mapping uses BR4 data z-1;
3. **its label candidates**, which come free with the rendered tile.

Geometry LOD, map LOD, BR4 data LOD and streaming then all come from **one selection pass**.

### 2.1 Selection (CPU, every frame)
- **Roots:** z8 tiles (103 km) within about 150 km of the camera.
- **Recursion:**
  1. Cull the node's box against the view frustum. The box's min/max height is known from loaded
     terrain, otherwise from the parent.
  2. Estimate on-screen texel size: `px_per_texel = (tileSize / 384) * f / distance`, where
     `f = 640 / tan(25 deg) = 1372 px` (50 deg fov, 1280 px tall).
  3. **Refine while `px_per_texel > tau`** (tau about 1.2) and `z < maxZ`.
- A node is drawn at about 2-3.5x its own size in distance, so the map is always close to 1 texel
  per screen pixel: exactly the zoom a 2D map would pick for that scale.
- **Estimate:** 30-60 nodes on screen, about 60-120k triangles. That is fewer than now, with far more
  reach and near detail. Frustum culling is built in.

### 2.2 No flicker, no black: the replacement rules
- **Children:** a node is replaced by its 4 children only when **all 4 are drawable**. Until then
  the parent draws and the children are requested.
- **Missing node:** a node that is wanted but not loaded is covered by its nearest loaded ancestor.
  There is never a hole.
- **Texture fallback is separate from geometry:** a node whose own map tile has not arrived samples
  its nearest textured ancestor's texture through a uv scale and offset (per-draw constant).
  Terrain loads fast (a single terrain tile serves 256 nodes), so the **shape sharpens within a
  frame or two and the map sharpens when its render lands**, with no popping to the colour ramp.

### 2.3 Where each node's heights come from
- **Source tile:** node z uses terrain tile **zt = clamp(z - 4, 7, 16)**, taking the 32x32 sample
  window (512 / 16) it covers. The tile's 2 px overlap gives correct edge normals.
- **Effect:** one terrain download feeds 256 nodes, so terrain traffic stays small.
- **Geometry max zoom:** z20 (25 m node, 0.78 m cells = native z16 data). **Zooming onto Chopok's
  summit refines to about 0.8 m cells**, loaded asynchronously by the same rules.
- **Map texture max zoom:** about z18 (100 m tile at 384 px = 0.26 m/px). Deeper nodes reuse an
  ancestor sub-rectangle, since BR4 has nothing beyond z16 data anyway.
- **Adaptive depth: stop where the data stops.** Selection is top-down, so a terrain tile's parent
  is almost always already decoded. At decode time, compare the tile with a bicubic upsample of its
  parent's quadrant: the same test as section 1.1, one pass over 512x512 floats, a few ms on the
  terrain worker.
  - **Rule: the tile is pure interpolation if the MAXIMUM absolute residual against a bicubic
    (a=-0.5) upsample of its parent is at most 0.12 m.** That is a hard bound, not a tuned
    threshold: both tiles are rounded to 0.1 m, so an exactly interpolated tile can differ by at most
    about 0.05 m (own rounding) plus the same again from the parent's rounding. Measured: interpolated
    levels show max 0.05-0.06 m; the weakest REAL level anywhere in the 12 sites shows max 0.95 m
    (Czechia z15), about 8x above the bound. Do NOT use rms: China z13 (0.089 rms, p99 0.28) and
    Poland z15 (0.092 rms, p99 0.33) are indistinguishable on rms yet one is junk and the other a
    level above real detail.
  - If the rule fires, the tile adds nothing. Mark that subtree **"terrain exhausted at zt-1"** and stop
    requesting deeper terrain under it. Deeper mesh tiles can be built by cubic upsampling the last
    real tile's samples (identical to what the server would have sent), so refinement for the map
    texture's sake costs no download.
  - This handles CZ/SK (stops after z16), the 1-5 m national models (z14-z16) and the 30 m world
    model (about z11) automatically, including tiles that straddle a border: the marks are per
    subtree, not per country.
  - Store the marks in a small persisted map of tile key to exhausted flag, so later visits do not
    even request the first redundant level.
- **Geometric-error refinement (Stage 1 refinement, optional):** besides the texel-size rule, a node
  could refine its MESH only where its 32x32 grid deviates from the finer terrain by more than about
  1 screen pixel. That means fewer triangles on smooth slopes and in 30 m regions, more on ridges.
  Start with the texel rule alone and add this only if the triangle count is the limit.
- **Height lookups:** a `HeightService.HeightAt(x, z)` returns the finest decoded terrain tile
  covering a point. It replaces `HeightField` for camera clearance, tap-picking occlusion, billboard
  placement, and `PeakFinder` (run per terrain tile).

### 2.4 Coordinates and precision
- **Vertex frame:** each node's vertices are stored relative to the **node's own origin**. A tiny
  immutable per-node constant buffer holds that origin relative to the world origin.
- **Re-anchoring:** when the camera moves more than about 30 km, the world origin moves and only
  those small buffers are rebuilt. float32 never sees large numbers, however far you fly.
- **Scale:** the Mercator scale stays fixed at the session's start latitude. That is at most a 3%
  uniform scale error 200 km away, which is invisible.
- **Unchanged:** curvature and exaggeration stay as they are.

### 2.5 Loading pipeline
- **Priority queues:** ordered by screen-space error and on-screen weight. A request that is no
  longer wanted when it reaches the front is dropped, not processed.
- **Workers:**
  - *Terrain* (fetch + decode): 2 workers. Decoded float tiles are kept in a RAM LRU of about
    32 tiles (1 MB each).
  - *Map tiles*: 2 workers, using the existing D2D sink and disk cache path, as the drape uses today.
  - *Mesh build*: CPU, about 5 ms per node, on the terrain workers.
- **UI-thread upload budget per frame:** at most 1 texture and about 4 meshes, so no frame stalls
  for more than about 20 ms.
- **GPU budget:** LRU-evict nodes not drawn for a while, capped at about 180 nodes. That is about
  140 MB of textures at 384 px, or about 60 MB at 256 px (see open question 3).

---

## 3. Stages

| # | Stage | Size | Gate (on device) |
|---|---|---|---|
| 0 | **Frustum culling** of the current chunks (block + rings): box test per chunk per frame. | small | fps back toward 40 when looking one way |
| 1 | **Quadtree, geometry only** (ramp colours): nodes, selection, replacement rules, terrain queue, `HeightService`, per-node origins, eviction. Replaces the 3x3 block, the rings and `HeightField`; panning becomes unlimited, so this IS streaming. | large | no holes or cracks while flying; fps at least current; memory flat over a long session |
| 2 | **Map textures per node** plus ancestor-uv fallback, priorities, cancellation. Replaces `TerrainDrapeLoader`. | medium-large | cold and warm fly-through logs: render cost per zoom, queue depth, time to sharp |
| 3 | **Labels, POIs, peaks per node**: place names from each drawn node's tile candidates (zoom-appropriate: towns far, villages near); POI lookup per view, debounced; `PeakFinder` per terrain tile. | medium | labels stable while moving, no duplicates |
| 4 | **Cache policy for streaming**: size-based budgets (the size ledger exists now), a separate 3D bucket or SLRU so 3D flying cannot evict the 2D home area; raise the 1000-entry source cap. | small-medium | 2D home tiles survive a 3D session |
| 5 | Polish, optional: distance fade to the ramp as a style choice (with LOD the map can reach the horizon cheaply), 75% render scale, 1 px tile gutters against hairline seams. | small | - |

**Stage 0 status: IMPLEMENTED** (per-chunk AABB vs frustum test in `TerrainRenderer.Render`, curvature drop and exaggeration included in the box; skirts included in bounds). Not yet device-measured.

**Stage 1 status: IMPLEMENTED, builds clean, NOT device-tested.** `Terrain3D/TerrainQuadtree.cs` (nodes z8..z20, 32x32 cells, terrain tile zt=clamp(z-4,7,16), 2 workers nearest-first, children replace a parent only when all visible children are on the GPU, skirts on all 4 sides, adaptive tau 16-48 px/cell to keep ~130-240 nodes, tile LRU 40, GPU cap 260 nodes). Renderer: `DrawQuadtree`, 4 uploads/frame, eviction. `HeightService` = `TerrainQuadtree.HeightAt` (finest loaded tile, else start block). Camera pans freely (clamped to 250 km). The 3x3 start block remains only as coordinate frame, POI/peak source and HeightAt fallback. StartDrape/StartRings are no longer called (map drape + rings are OFF until Stage 2; the dead code and TerrainRings/TerrainDrape files remain). Deferred from the plan: per-node origins/re-anchoring, exhausted-data detection (nodes just refine to z20), persisted marks.

**Stage 1 update (2026-11-13), what changed after device tests** (full list in the memory note `phone-terrain-3d.md`, section "Stage 0-1"): partial-quadrant fallback, target-level-only requests with a rough z8-z10 base, demand-based detail governor, finer-mesh fallback (CoverFromDescendants), on-demand "stepping stones" enabled only after the first complete picture, hysteresis, 6 network workers, centre-first priority, 40% frustum prefetch, smoothed/faded camera height, 2D ortho mode. Still open: occasional flicker to low detail while panning (hole whose parent tile needs a 1-3 s network fetch; prefetch is the latest fix, unverified). Next planned: Stage 2 (per-node map textures), then Stage 3-4 (labels, cache policy / RAM cache).

**Done 2026-11-12:** settings option "Velikost mezipaměti" (1x/2x/4x/8x multiplier of both disk-cache caps, `Core/CacheSizeSettings.cs`); the untextured colour ramp rewritten to match the map (light greens, cream fields, grey rock, snow from ~1950 m, steep faces go rock) instead of the dark hypsometric tint.
**Final-stage idea (user, optional):** fetch z10 BR4 tiles and sample land-use colour (forest green / field cream / city brown) to tint the distant untextured terrain per area; sectoring for relative snowline is not needed with the slope+altitude ramp.
**Open:** frame rate falls to ~2 fps for a few seconds while tiles load/drape (needs a log; suspects: CPU/GPU contention from tile rendering on 2 cores, per-tile texture upload on the UI thread).

**RAM cache (user suggestion, ~800 MB available on the Lumia 1020):** add an in-memory LRU in front of the disk caches for decoded terrain tiles and rendered map-tile pixel arrays (budgeted in bytes, e.g. 150-250 MB, not entry count), so revisiting an area or LOD parent/child switches never touch disk or the renderer. Fold into Stage 4 (cache budget).

Stage 0 is independent and worth doing first. Stages 1 and 2 are the core; 3 and 4 can be swapped.

---

## 4. Risks and open questions
1. **Map tile throughput (about 2 s per tile cold)** is the real streaming bottleneck; flying fast
   will outrun it. Mitigations: ancestor-texture fallback (it never looks broken, only blurry),
   priority and cancellation, and cache warmth. Render cost by display zoom must be measured in
   Stage 2. Coarse tiles may cost more than z14 because of more raster background and bigger features.
2. **Cache churn**: see 1.4. Stage 4 is required before this becomes a real feature, not a nicety.
3. **Texture scale:** 384 px (scale 1.5) shares disk-cache entries with the 2D map but uses 2.25x
   the memory of 256 px. 256 px means separate cache entries but a budget of about 60 MB. Decide in
   Stage 2 from measured memory.
4. **Terrain resolution varies by region** (z16 in the six central-European sites tested, z13 in the
   Dolomites, z11 for the global model everywhere else tested). The max-residual rule in 2.3 was
   checked on all 12 sites and separates cleanly. **Still untested:** a flat lowland tile (real data
   with amplitudes under 0.1 m would look "interpolated", which is harmless but should be confirmed),
   ocean or no-data tiles, and a tile that straddles a data-source border.
5. **Seams**: skirts handle geometry cracks between different-LOD neighbours (proven by the rings).
   Neighbouring textures from different zooms meet with a visible detail step; this is accepted.
6. **Draw calls**: 60-120 nodes plus labels and icons. That should be fine at feature level 9_3,
   but watch it in Stage 1.
7. **What gets removed**: the 3x3 `HeightField` stitch, `TerrainRingLoader`, the fixed
   `TerrainDrapeLoader` and the camera clamp. Picking and `PeakFinder` move to `HeightService`.
