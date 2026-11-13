# Plan: split the 3D renderer into layers (like the old 2D modules), extensible to GPS, routes, 3D models, buildings, lifts

Written 2026-11-13, revised the same day after the user's answers. Nothing of this is started. Do it BEFORE adding GPS, pins, route
drawing and the POI chooser.

## Decisions taken (user)
- Layers first live in the phone project, folder `Terrain3D/` (+ `Terrain3D/Layers/`). They must NOT use Core/Platform/Loc/MapStyleSettings,
  so moving them to the shared project (`MapRender.D3D`) later is mechanical.
- Hybrid design: `RenderLayer` is the extension point (a layer owns its shader, buffers and draw, so anything is possible, including
  animated 3D models, 3D buildings, 3D ski lifts), PLUS shared building blocks for the common cases (lines, markers) so GPS/route/metro/
  ski track do not each need a shader.
- Overlays are depth-TESTED in the tilted 3D view (hidden behind a ridge, like POI icons today). Straight down nothing changes.
- Performance rule: layers must not cost frame time when idle; per-layer CPU timing shown in the debug drawer.

## Why
`Terrain3D/TerrainRenderer.cs` is 2490 lines, 132 fields, one class: all HLSL as one string (lines 40-450), device/state setup
(455-660), scene/rings/tile textures/peaks (657-940), picking (941-1030), quadtree select/draw/shading (1030-1380), map textures
(1395-1680), reload/release (1680-1770), `Render()` with the fixed pass order (1773-1975), text (1977-2057), POIs/lines/grouping (2057-2460).
`Pages/Terrain3DPage.xaml.cs` (734 lines) mixes gestures, camera, jump spots, toggles, status.
The DATA side is already separate classes with no SharpDX/page dependency: `TerrainQuadtree`, `HeightField`, `MapTileStreamer`,
`LabelSystem(+Lines)`, `PoiStreamer`, `TerrainMemoryBudget`, `TerrainCameraState`. The page talks only to `Terrain3DHost`
(via the `Terrain3DLauncher` statics, so SharpDX never reaches the page's JIT).
Facts seen in the code: the quad index buffer is built three times (text, POI, line); every state (depth/blend/sampler) is set inline in
`Render()`; `Compile()` runs HLSL at runtime for every entry point at startup (4+ ms-scale logs per shader), so every new shader costs start time.

## Core types (Terrain3D/Layers/)
- `IRenderLayer` (+ `RenderLayerBase` with no-op defaults):
  `Name`, `Pass`, `Order`, `Enabled`; `Initialize(GpuContext)`, `Update(FrameInfo)` (cheap CPU work, may swap in data prepared by a worker),
  `Draw(GpuContext, FrameInfo)`, `OnMapReloaded()` (style switch), `Release()`/`Dispose()`, `CollectPicks(PickQuery, List<PickHit>)`.
- `LayerPass` enum, fixed order, layers sorted by `Order` inside a pass:
  1. `Terrain` (depth write, opaque): terrain chunks, quadtree, rings.
  2. `Opaque3D` (depth write, opaque): 3D models, buildings, lift pylons. Must be before any transparent thing.
  3. `Overlay` (depth test, no write, alpha): lines laid on the ground (POI lines, route, metro, ski track).
  4. `Billboard` (depth test, no write, alpha): POI icons, peak/place labels, markers (GPS, pins, skier sprite).
  5. `Text` (no depth, last): map text.
  This is exactly today's order, so step 4 below changes no picture.
- `FrameInfo` (one object reused every frame, no per-frame allocation): camera, eye, view, proj, viewProj, frustum planes, viewport size,
  exaggeration, ortho flag, `TimeSeconds` + `DeltaSeconds` (for animations), `IHeightSource`, `Drop(x,z)`, `GroundHeight`, `IsOccluded(point)`,
  `WorldFromLatLon(lat, lon, [height])`, 2D display zoom, `MetersPerPixel`.
- `GpuContext`: device/context, shared states (depth write / no-write / off, opaque / alpha / premultiplied blend, linear + anisotropic
  samplers, rasterizer), the frame-constants buffer (slot b0, already bound before layers run), `ShaderLibrary`,
  `CreateImmutable<T>`, `DynamicBuffer<T>` (map-discard, grow-once, version-checked rewrite), one shared `QuadIndexBuffer(maxQuads)`,
  `ResetDefaults()` called at pass boundaries. Rule: a layer sets every state it needs; it never relies on the previous layer.
- `ShaderLibrary`: HLSL per layer as its own C# const string file (no async file loading in constructors), plus one shared `Common` block
  (FrameConstants cbuffer, curvature helper, world-to-clip). `Get(entry, profile, source)` compiles LAZILY on first use and caches.
  Optional later: persist compiled bytecode in LocalFolder keyed by hash(source+entry+profile) to cut start time (also helps new layers).
  A layer that is disabled never compiles its shaders.
- Services (not layers, owned by the renderer, passed to layers that need them): `MapTextureManager` (texture choice/upload/eviction,
  tightly bound to quadtree nodes), `PoiIconCache` (GPU icon textures), `PickingService`, `TerrainMemoryBudget`.
- `TerrainRenderer` becomes the coordinator: device, depth buffer, frame constants, `FrameInfo` build, ordered layer list, service
  ownership, `AddLayer/RemoveLayer`, `ReloadMap` (calls `OnMapReloaded` on each layer), per-layer CPU stopwatch.

## Layers
Existing code moved, behaviour identical:
- `TerrainLayer` (Pass Terrain): chunks, `DrawQuadtree`, far rings, shading, `OrthoDisplayZoom`; uses `MapTextureManager`.
- `PoiLineLayer` (Overlay) then replaced by the generic `PolylineLayer` (below), fed by `PoiStreamer`.
- `PoiLayer` (Billboard): `UpdatePois`, `GroupPois`, icon quads, uses `PoiIconCache`; feeds picking.
- `PeakLabelLayer` (Billboard): `BuildPeakLabels`, `AddPlaceLabels`, `VisiblePlaceLabels`, billboard groups.
- `TextLayer` (Text): `DrawMapText`, `LabelSystem`, glyph atlas, text VB.
New, built on shared blocks:
- `PolylineLayer` (Overlay): named line SETS (id -> points in lat/lon, width px or metres, colour, outline, dash, z-order) expanded to
  screen-space quads in ONE dynamic buffer and ONE draw call. Used by POI lines, metro, navigation route, ski track, lift lines.
- `MarkerLayer` (Billboard): named marker SETS (lat/lon/height, sprite or procedural kind such as dot/ring/arrow, pixel size, heading,
  accuracy radius in metres, opacity), one buffer, one draw. Used by GPS (dot + accuracy circle + heading arrow), pins, skier icon.
(GPS, route, pins are NOT layers or controllers: they are MODULES, see "Modules" below. They only feed these two layers.)
Future modules (own layer, own shader, same interface; nothing else in the renderer changes):
- `Model3DLayer` (Opaque3D): instanced meshes with per-instance world transform (lat/lon/height/heading/scale), optional animation
  (node transform clips or skinning) driven by `FrameInfo.TimeSeconds`; used for the skier in the ski tracker and anything else.
  Open: model format (e.g. glTF baked by a PC tool to a simple binary; no loader exists on WP8.1) - decide when we get there.
- `BuildingLayer` (Opaque3D): extruded footprints from vector-tile building polygons (check the tiles carry them) or from a data feed.
- `LiftLayer` (Opaque3D + moving cabins): in supported resorts, cable and pylons from the lift geometry (already available as POI
  linestrings), cabins moving over time. Shows the intended pattern: a layer = data feed + own draw + own picking.
## Modules (decided: same idea as the 2D app today, three tiers)
Tier 1 LAYERS (Terrain3D/Layers, GPU only, no app dependencies, later the shared project): everything above.
Tier 2 MODULES (app project, new folder e.g. `Modules3D/`, one folder per module like `Modules/Gps`): a module owns its layers or sets on the
shared layers, takes data from app services (smoothed GPS fix, route planner, POI lookup, search results), handles taps, publishes on the
module bus. Same lifecycle and vocabulary as the 2D modules: `Id`, `Initialize(context)`, `OnViewChanged(...)`, `IMapTapTarget`
(priority list), `IModuleBus`, `IBackgroundRunner`. New 3D context `IModuleContext3D : IModuleContext` adds: add/remove layers, polyline and
marker sets, the picking service, camera get/animate, lat/lon <-> screen conversion, style-changed event. The 3D host feeds a
`MapViewState` derived from the camera (exact when straight down) so unchanged chrome modules keep working.
Tier 3 XAML HOST (`MapControl` + the page): LOADS and runs the modules (registration, lifecycle, bus, tap routing, `MapViewState`, the Chrome
band for UI modules). Gestures, camera controller, debug helpers live here too; no feature logic.
DEPENDENCY RULE (user): the GPU renderer knows nothing about modules. It exposes only a small layer API (add/remove layers, polyline and
marker sets, picking service, camera, lat/lon <-> screen, style-changed event). `IModuleContext3D` is implemented by the XAML host
(`MapControl`) as a thin adapter over that API. Direction: modules -> MapControl -> renderer; never the other way. So the renderer (and
its layers) can move to the shared project without any module, XAML, bus or app service.
Decision (user): NEW 3D module classes next to the 2D ones; the non-visual cores are shared/moved (GPS smoothing, `RoutePlannerClient`,
ranker, `PoiLookup`/`PoiGridCache`, search client). When the 2D map is retired the 2D modules are just deleted.
Decision (user): Compass, Spinner, GpsButton etc. also stay MODULES, but UI modules (XAML visual in the Chrome band via `IMapOverlay`,
no GPU). Assumption to verify when reading them: they only need `MapViewState` + bus, so they should work unchanged.
Module list to build (3D):
- `Poi3D` (icons via `PoiLayer`, POI lines/metro via `PolylineLayer`, stop signs, tap + chooser via `PickAll`), `Gps3D`
  (`MarkerLayer` dot/ring/arrow, uses existing smoothing), `Route3D` (route + colours + countdown via `PolylineLayer`), `SearchPins3D`
  (`MarkerLayer`), `Labels` and peak/place names stay renderer core (always on, tied to the terrain pipeline).
- UI modules reused: Compass, Spinner, GpsButton, later Settings/layers button; search panel and navigation panel stay app UI on the page.
- Future modules: `SkiTrack` (polyline set + `Model3DLayer` skier), `Buildings3D`, `Lifts3D`, each with its own data feed.
A module = its layers/sets + its data feed + tap handling. Tap routing is the same priority list as 2D (`IMapTapTarget`), fed by `PickingService`.

## Performance rules
- No allocation in `Draw`/`Update` (reuse arrays and lists); no per-frame buffer rewrites unless the content version changed.
- Data feeds run on worker threads and publish immutable snapshots; layers swap them in `Update` (the pattern `PoiStreamer.CopyReady*` uses).
- A layer with nothing to draw returns immediately and sets no state; disabled layers are not even initialised or compiled.
- Shared blocks (PolylineLayer, MarkerLayer, shared quad index buffer, shared states) keep draw calls and shaders few; a layer with a
  special need may still bring its own shader, it just pays its own start cost.
- Debug drawer shows CPU ms per layer (stopwatch around `Update` + `Draw`) so a regression is visible at once. Compare against a
  baseline taken before step 1 (frame times at the six Jump spots).
- Virtual calls per layer per frame are negligible (a dozen layers); the real costs are state changes, draw calls and buffer uploads.

## Picking
`PickingService` is the single owner of the pickables (today filled from three places). Layers implement `CollectPicks(query, hits)`
with screen position + radius; the service sorts. `Pick()` returns the best, `PickAll(x, y, radius)` returns all (POI chooser).

## Steps (each builds and behaves identically before the next; build after every one, device check after steps 4 and 6)
0. Baseline: log frame times and screenshots at the six Jump spots.
1. `GpuContext` (+ states, samplers, `DynamicBuffer`, shared `QuadIndexBuffer`) and `ShaderLibrary` (+ HLSL split per layer, lazy compile);
   `TerrainRenderer` uses them. No visual change.
2. `FrameInfo`: `Render()` builds it once; helpers (`Drop`, `IsOccluded`, `ScreenRect`, frustum) move onto it.
3. `IRenderLayer`, `LayerPass`, the pass loop and per-layer timing; wrap the existing sections as layers, from the end of `Render()`:
   `TextLayer`, `PoiLayer`+`PeakLabelLayer`, POI line drawing, then `TerrainLayer` + `MapTextureManager`.
4. `PickingService` + `PickAll`.
5. Split `Terrain3DPage` into gestures/camera controller, jump-spot debug helper, the page.
6. `PolylineLayer` (replaces POI line drawing) and `MarkerLayer`; module host (`IModuleContext3D`, registration, tap routing);
   then the modules `Poi3D`, `Gps3D`, `Route3D`, `SearchPins3D` one at a time; reuse the chrome modules.
7. `MapControl` public API (camera get/set + events, pins, route, GPS, tap/POI events, loading state, style). Search panel, navigation
   panel, +/-, compass, spinner, saved view stay APP UI on the host page.
8. Later, on demand: `Model3DLayer`, `BuildingLayer`, `LiftLayer`; moving `Terrain3D/Layers` into the shared project.
Risks: draw order and GPU state are implicit today (each layer must set its own depth/blend); the vertex-shader constants are one shared
cbuffer; `ReloadMap`/`ReleaseScene` must call each layer; the 9_3 profile limits shader size, so keep shaders small; text collision
(`LabelSystem` markers) must still see POI icons and later GPS/pins (markers feed the collision index through the same snapshot).

## Then the POI chooser (small)
Old 2D (`Modules/Poi/PoiModule.cs` `TryHandleTap` / `ShowChooser`): hit-test all POI within ~9 mm (DPI based slop), nearest first; one hit ->
`OpenPlaceRequested` straight away; several -> centred Popup list (icon + title), a pick publishes `OpenPlaceRequested`. 3D today:
`TerrainRenderer.Pick` keeps only the best candidate and `Terrain3DPage` shows one card. With `PickAll` (step 4) use the same slop and share
the chooser UI.
