# Plan: 3D renderer (2D mode) vs old 2D map: shading and text parity

Status 2026-11-13: IMPLEMENTED and building clean, NOT yet device-verified: T1 (size), T2 (numbers), T3 (duplicate fragments), T4 (icons: road names slide, place names ignore icons), T5 (retry), 1a-1c (hillshade). T6 not done (only if bends still reject). Written 2026-11-13 from the six comparison pairs in
`screenshots/` (taken with the 3D page's Jump button) and `log_e.txt` from the same run.

## 1. Shading: the 3D view is darker and flatter

### What the screenshots show

| | old 2D | 3D (2D mode) |
|---|---|---|
| Flat beige ground (HVS Z17), most common colour | (240,231,213) | (212,201,183) |
| Light-grey ground (HVS Z15) | (241,240,229) | (212,209,199) |
| Median luminance, Chopok | 191 | 165 |
| Median luminance, HVS Z17 | 231 | 200 |

The 3D pixels are reproduced exactly by the current shader (`PSTerrainMap`):
- Light = ambient (0.46, 0.48, 0.54) + sun (0.62, 0.58, 0.50) x cos. Flat ground gets 0.88, so
  everything, even flat ground, is darkened by about 12%.
- Saturation is pushed 1.2x first. Beige: 240 -> 241.7 x 0.879 = 212.5 (measured 212).

The old 2D map does something different (`HillshadeShaderSource.ComputeHillshade` + `HillshadeBaker`):
- It is a **black overlay with alpha**, so the result is tile x (1 - alpha). **Alpha is 0 on flat
  ground**, so flat ground keeps the tile's own colour.
- Alpha = f(diffuse x steepness). It reaches center-opacity at a slope perpendicular to the sun and
  max-opacity facing away from it. Both are taken from the style per zoom (has_N) and scaled by 0.6
  (user request). At z15 that gives max 0.45 x 0.6 = 0.27, so the darkest shade is x0.73.
- Its normal is exaggerated **8 x shade-zFactor**: about 11x at z15, 14x at z14, 17x at z13. Even
  gentle slopes therefore get full directional shading, which is where the "punch" comes from.
  The 3D view shades the true slopes (exaggeration is forced to 1 in 2D mode). Only genuinely
  steep faces get dark, and the rest stays a uniform mid-tone.
- **The sun comes from a different direction.** Because of the 2D Sobel sign convention, the 2D
  light comes from the screen's upper right (NE when north is up), 35 deg high. It is rotated with
  the map, so it stays fixed on screen. The 3D sun is fixed in the world, from the SE, 42 deg high.
  North-facing slopes are lit in 2D and dark in 3D, which is the whole north side of Chopok in the
  screenshots.
- Near-flat noise is faded out (FlatDampStrength 0.7 over a 1..6 m raw-gradient range).

### Fix

1a. **2D mode uses the 2D formula exactly.** In `PSTerrainMap` (and in the ramp shader for the far
    rings), when the view is orthographic:
    - Build the 2D-convention normal from the mesh normal n (y up, z north):
      `n2 = normalize(-n.x*K, n.z*K, n.y)` with `K = 8 x shade-zFactor`.
    - `diffuse = (1 - dot(n2, sun2)) / 2`, `steep = 1 - saturate(n2.z)^5`, `f = diffuse x steep`.
    - Two-segment alpha ramp (center, max), the flat-noise damp from the raw slope, and
      `colour = albedo x (1 - alpha)`.
    - No ambient multiply and no saturation push.
1b. **Same per-zoom parameters as the 2D map.** On the CPU, look up the hillshade raster layer's
    source for display zoom round(2D zoom), then its has_N processor, the same way
    `HillshadeBaker` does: zFactor, center and max opacity x 0.6. Also compute `sun2` from
    `HillshadeConstants.DefaultSunDirection` rotated by the camera yaw (as `GetEffectiveSunDirection`
    does). Pass both in the frame constant buffer, in the existing pad slots.
1c. **3D (perspective) mode uses the same function**, so switching 2D <-> 3D does not jump in
    brightness: flat = 1.0 and the sun is fixed to the screen. It uses a smaller K (start at 3; the
    geometry already shows the relief) and keeps the fog. Tune this on the device.

Verification: re-take the six Jump spots. Flat ground must come out at exactly the 2D colour, and
the luminance percentiles should be within a few levels (scratch script `px2.py`).

Open question: the 2D upper-right light may come from an unverified Sobel sign in the port; the
real mapy.cz may light from the upper left. If the upper left is wanted, it is one sign for both
renderers.

## 3. Text: wrong size and missing names

Principle (user, 2026-11-13): the old 2D map's text is NOT the reference. It has its own bugs. The
reference is the real mapy.cz engine (`WASM-LABEL-PIPELINE.md`, the decompile). The old map is only
used here to spot names that are missing or the wrong size. Each fix below stands on the style data
or the real engine's rules, not on how the old map's code happens to work.

### Size (T1)

- **Point labels (place and POI names) are about 1.33x the 2D size.** Measured: "Haj ve Slezsku"
  186 -> 248 px, "U Stare reky" 88 -> 118, "MARTINOV" 98 -> 125.
  - `LabelSystem.BuildLayout` uses `Size x displayScale(2) x 0.6 = 1.2 x Size`. Candidate sizes are
    already in tile pixels, and in 2D mode a tile pixel is a screen pixel, so the old map draws
    exactly `Size`.
  - The other ~10% is font: 3D uses the bundled Inter, while the old 2D point labels are XAML
    TextBlocks in Segoe UI.
- **The halo is ceil(HaloRadius x 2) px** instead of HaloRadius, so it is visibly thicker.
- **The wrap width is WrapWidth x 2**, so "Nanebevzeti Panny Marie" stays on one line instead of two.
- **Road names are already 1:1** (size x screen px per tile px). The crops confirm the same size.

Fix: point size = `Size`, halo = `HaloRadius` (fractional, not ceil), wrap = `WrapWidth`, in both
modes (points are screen-space in 3D too). Keep Inter; switching to Segoe would match the old map
exactly but leave the real map face.

### Missing names

T2. **Digit-only labels are dropped on purpose** (`MapTileStreamer.ConvertLabels`). This removes
    every house number (all ~35 missing at HVS Z17), spot heights ("315") and road numbers ("321",
    "274"). Fix: keep them. Raise the point caps in 2D mode (`MaxAccepted` 150 -> ~400,
    `MaxExamined` 500 -> ~2000). They have low draw order, so they fill in last.

T3. **Duplicate road polylines create U-turn chains.** This is the biggest line bug.
    - `TileRenderer` keeps a line's whole data-tile polyline (unclipped) in every display tile it
      touches. At z15+ the same street arrives in 2-6 display tiles as identical copies.
      `LineAssembler` then joins copy 2, reversed, onto copy 1, so the chain runs there and back.
    - Log: "17. listopadu ... turn 180 > 50", "Nad Porubkou turn 180", "Krupova dolina turn 180".
      At Jasna, 367 of the 590 instances tried were duplicates.
    - On screen: trail numbers split as "550 1", "245 0", "550 2", "Otupnianka" scattered across a
      bend, and straight streets missing.
    - Fix: in `BuildChains`, drop identical fragments (quantised vertex hash, either direction)
      before `Assemble`. As a safety net, split a chain at any vertex that turns more than 150 deg.
      Expected: far fewer bend rejects, no gapped numbers, and a large cut in line work per pass.

T4. **POI icons block text.** Every streamed POI icon and peak billboard is a collision obstacle for
    both place names and road names. The old 2D label module does not know about icons at all.
    - Bus stops sit on streets, so street names collide: Poruba had 22 collisions out of 49 unique
      names tried.
    - "Priehyba" (Jasna) and "Dohnalkuv park" (HVS Z17) are hidden behind icons.
    - Recommended fix: road names slide along their line by up to +-6 characters to clear icons
      (the desktop renderer's section 12a approach, `WASM-LABEL-PIPELINE.md`) and are placed anyway
      if nothing clears. For place names, check the decompile for how the real engine treats
      markers before choosing between "icons block" and "icons ignored". The old map ignoring them
      is not a reason on its own.

T5. **2D incremental mode never retries a rejected name.**
    - `_decPoints` / `_decLines` record every examined candidate, rejected ones included.
    - A road anchor inside the 20% gather margin but with no glyph on screen is rejected ("flat")
      and stays decided. When it is panned into view, it is skipped until it leaves the +-0.5-screen
      keep region.
    - A name rejected by a label that later goes away (for example a coarse-tile label dropped when
      the finer tile arrives after a jump) is never tried again.
    - Fix: "decided" means placed only. Rejections carry an obstacle generation, which is bumped
      whenever a kept label is dropped, and are retried when it changes. Off-screen rejections are
      never recorded.

T6. **Bend rejects on genuinely curvy lines**, for example "Hrabynka" turn 57 > 35 and "Opava"
    38 > 35. The 1.2 px Douglas-Peucker simplification concentrates curvature into fewer, sharper
    corners. If this is still frequent after T3: take each glyph's direction from the chord across
    its advance instead of the segment under the pen, and lower the simplification to ~0.5 px.

### Not changing

- Peak billboards ("Chopok 2025 m", "2005 m") are 3D scene features and stay.
- The old 2D map's own text bugs ("Soko ska", "Ces ta hrd no", "502" for "5502") are the old
  arc-length walker; they are not a target.
- POI icon offset in the old 2D map (user note 2): not part of this plan.

## Order

T3 -> T1 -> T2 -> T5 -> T4 -> (T6 if needed) -> 1a/1b -> 1c. Each step is built separately. After
the text steps and after the shading steps, the six Jump spots are re-shot so the pixel and label
comparison can be re-run.
