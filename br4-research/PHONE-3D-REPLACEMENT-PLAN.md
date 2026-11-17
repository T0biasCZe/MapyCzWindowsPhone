# Replacing the old 2D map view with the modular 3D renderer

Started 2026-11-13 (right after the renderer was split into layers, commit a2a1f05). Git repo exists since then (user t0biascze).

## What "the old 2D renderer" is
- DISPLAY side, to be removed: `Map/MapView` bands + `Modules/Renderer/RendererModule`, `Modules/Labels/*` (LabelModule, LabelSurface),
  `Modules/Hillshade/*`, `HillshadeBaker/HillshadeGpuHost`, 2D-canvas parts of `PoiModule`, `GpsMarkerModule`, `SearchPinsModule`,
  `RouteModule`, `StopSignsModule`.
- KEEP: the tile RASTERIZER (`MapRender.Shared` TileRenderer/Raster/Label/Text + `D2DTileSink`, `RTTileStore`, `DiskTileCache`,
  `SourceTileDiskCache`): the 3D map's textures are rendered by it (`TerrainDrapeLoader.GetTile`). Also all non-visual cores
  (route planner/progress, GPS smoothing, search client, POI lookup/cache, backpack, settings, bus, module contract).

## Architecture (decided with the user)
renderer (Terrain3D/, layers, no module knowledge) <- `MapSurface` (Map/, hosts the SwapChainPanel + renderer, scene load, render loop,
idle throttle, camera bridge, picking) <- `MapView` (Map/, app shell: gestures, follow-GPS, rotation modes, top bar, menu, search/navigation
panels, module host, tap dispatch) <- modules (Modules/, talk over the bus).
`MapViewTransform` (centre / zoom / rotation, 2D maths) stays as the map's camera model; `MapSurface` converts it to the renderer's
top-down (or tilted) camera every frame, so gestures, follow, compass and all chrome modules keep working unchanged.
Camera: Distance = mpp * viewportHeight / (2 tan(fov/2)), mpp = local tile metres at the zoom / tile pixels (as the Jump button did);
yaw = -RotationDegrees.

## Steps (each builds; commit after each)
C1 MapSurface + MapView on it; Renderer/Hillshade/Label modules removed from MapPage; Spinner driven by a new MapLoadingChanged message.
C2 Overlay API on the renderer (`PolylineLayer`, `MarkerLayer`, plain-type proxies in Terrain3DLauncher); modules Gps (marker), SearchPins,
   Route (line), Poi (tap via PickAll + chooser), StopSigns.
C3 Delete the dead 2D display code and the old debug page (Terrain3DPage), csproj + resources cleanup, docs/memory.
Known gaps after C1-C3: tilt gesture in 3D mode (pitch is a fixed default; the layers button switches 3D on/off), saved tilt, ski tracker port.

## Status (2026-11-13, end of the session)
C1 (MapSurface + MapView), C2 (PolylineLayer/MarkerLayer/OverlayModel + Gps/Route/SearchPins/PoiTap modules) and C3 (old 2D display code, spikes,
the 3D test page and dead settings/menu entries removed) are done and committed (8761869, 0b32fca, 37acea5). Builds clean; NOT device-tested.
To check on the phone first: map shows and pans/zooms/rotates like before; GPS dot + ring; search pins + their taps; route line + balloons + grey travelled part;
POI tap (one hit -> place page, several -> chooser); style switch; 3D switch (fixed pitch); Settings > hillshade toggle (read when the map is created);
StopMapPage (its own MapView, stop badges are an XAML overlay); coming back from another page (the renderer is rebuilt from the loaded terrain).
Open: tilt gesture, GPS accuracy fill, dashed walking legs, XAML chrome in tilted mode, unused .resw strings, debug logging, Model3D/Buildings/Lifts layers.

## Update (night): see memory phone-terrain-3d.md "STATUS UPDATE 2026-11-13 (night)" for the uncommitted fixes (winter tile revision 30, line markers, line taps, persisted 3D camera, picker restyle, per-style texel target).
