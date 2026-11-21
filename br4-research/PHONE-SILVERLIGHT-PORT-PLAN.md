# Silverlight 8.1 port: the map as an embeddable control for other Silverlight apps

Status 2026-11-21: DESIGN ONLY. Nothing below is implemented. Feasibility was measured by compiling (nothing ran on a device). Rewritten from the design discussion of
2026-11-21 05:42-05:55 (which had never been written into a plan) plus what was learned later about the shared cache.

Related: `SILVERLIGHT-DIRECTX.md` (repo root: what DirectX can do in a Silverlight 8.1 app, measured on the Lumia 1020), `PHONE-3D-MODULAR-PLAN.md` (the layer architecture this builds
on), `PHONE-SHARED-CACHE-PROGRESS.md` / `PHONE-SHARED-CACHE-PLAN.md` (the shared SQLite cache both apps use), memory `silverlight-port-feasibility`.

## 1. Why

The ski tracker (`C:\Users\user\source\repos\GpxSkiTracker`) must log GPS every second with the phone locked. Only a Silverlight 8.1 app can (`ExecutionType LocationTracking`); a WinRT app
is suspended (Geolocator, silent-audio keep-alive and `DeviceUseTrigger` were all tried and failed). So the map has to run inside a Silverlight 8.1 app, and it has to be a
**control other Silverlight projects can embed** (the tracker first), not a standalone app. Bonus: under LocationTracking the location sharing can run in-process, so
`SharingBackgroundTask` becomes unnecessary there.

## 2. Feasibility (measured by compiling)

* `MapyCzWpClient` (the Silverlight host already in the repo) builds clean with all of `MapRender.Shared` (83 files, 10.7k lines: br4, style, rasteriser, labels, routes, POI, search,
  FRPC). The "C# 6 only" comments in Models.cs are outdated; the Roslyn override works for Silverlight.
* A probe Silverlight library (102 non-XAML app files + `MapRender.D3D` + SharpDX 2.6.3 WP8 ARM, `C:\Users\user\source\repos\GpxSkiTracker\packages\SharpDX.2.6.3\Bin\DirectX11_1-WP8-ARM`)
  compiles all 24 SharpDX-using files (6.9k lines: TerrainQuadtree, TerrainLayer, ModelLayer, PoiLayer, GpuContext, MapTileStreamer, TerrainRenderer) with no SharpDX errors. The `Raw*`
  structs that SharpDX 2.6.3 lacks occur only in the D2D files and `Terrain3DHost`.
* ~30k of ~44k lines carry over (Shared 10.7k, D3D 1.4k, app code without UI 18.5k). 12.7k lines are WinRT-XAML-bound and must be rewritten or left out: Pages 5.5k, Controls 2.6k,
  MapView/MapSurface 1.7k (gestures), UI modules 1.8k, Terrain3DHost 0.35k (SwapChainPanel -> DrawingSurface).

| Missing in Silverlight | Size | Answer |
|---|---|---|
| Direct2D tile sink (D2DDeviceHost, GeometryFactory, ResourceCache, TileSink) | ~700 lines | C++/CX component. Seam: `ITileDrawSink` (FillPath, StrokePolyline, Finish): C# passes point arrays. First version can use the CPU `PixelBufferSink` already in Shared (slower, no native code needed) |
| DirectWrite (DirectWriteGlyphRasterizer, LabelTextureFactory) | ~330+ lines | C++/CX component. `GlyphRunAnalysis` from native code is untested |
| HLSL compiled at run time (ShaderLibrary, HillshadeRenderer) | 2 files | precompile with `fxc` (`vs_4_0_level_9_3`) or native `D3DCompile` (worked in the spike) |
| `ConcurrentQueue/Dictionary` | 3 files | small shim (written in the probe, compiled) |
| `ExchangeActiveSyncProvisioning` | 1 call | trivial |
| `Loc.cs` (ResourceLoader) | 163 lines | own dictionary |
| Cache storage (new, 2026-11-21) | `TileStore` | the SQLite component must also be built for Silverlight (see 6) |

## 3. Project structure (decided with the user: a SEPARATE project, same shared libraries, Silverlight output)

```
MapRender.Shared        (exists, shared)  br4, style, rasteriser, labels, routes, POI ...
MapRender.D3D           (exists, shared)  hillshade
MapRender.Engine        (NEW, shared)     Terrain3D without UI, Platform, Core, modules without UI  (~18.5k lines, today inside MapyCzWpClientRT)
   |- MapyCzWpClientRT          RT host, behaviour unchanged: XAML pages + SwapChainPanel + SharpDX 4.2
   '- MapyCzWpSilverlight       Silverlight class library (.dll): the map control + Silverlight-specific parts
        '- MapyCzWpSilverlight.Native   C++/CX WinRT component (.dll + .winmd): DrawingSurface provider, D2D tile sink, DirectWrite, D3DCompile, TileStore
```

One source tree with two hosts, not a fork: fixes and performance work are made once; the RT app stays the working reference until Silverlight catches up. The engine code lives
inside `MapyCzWpClientRT` today, so step 1 is a file move into the new shared project (the RT app must still build and behave the same). Output of `MapyCzWpSilverlight` is a plain
Silverlight class library, NOT a .xap; the host adds a project reference and writes `<map:MapyMapControl x:Name="Map" />`.

## 4. The control and its API

Core of the control: the 3D surface, GPS dot, track, POI, compass, search. App pages (settings, place detail, route planning, reviews: 5.5k lines of XAML) stay out of the core;
possible later as UserControls or `MapyCzWpSilverlight.Pages`.

* Position comes from the host: `Map.UpdatePosition(lat, lon, accuracy, speed, course)`. The control must NOT start its own `Geolocator` (it would fight the tracker for the sensor).
* Control and events: `Map.CenterOn(...)`, `Map.FollowPosition`, `Map.Mode` (2D/3D), events `Tapped`, `PoiTapped`, `ViewChanged`.
* Settings: `Map.Configure(MapOptions)` (cache location, style, memory budget). No global `ApplicationData` settings the host does not know about. The label language follows the phone
  (no option, not part of any cache key).
* Host drawing, three levels (the user wants this much more customisable than `SetTrack` / `AddMarker`):
  1. **Data, no GPU code**: the host fills `OverlayModel` (markers, lines, custom meshes incl. skinned, models with position/scale/heading/trailers, textures, tap picking via
     `TerrainPickInfo`). To add: per-vertex coloured lines (track coloured by speed or altitude), filled polygons, 3D text/labels. ~90 % of cases.
  2. **Own layer, full control**: the host implements `IRenderLayer` and calls `Map.AddLayer(layer, pass, order)`; it gets `GpuContext` (device, states, buffer helpers) and
     `FrameInfo` (camera, matrices, viewport, frustum test, drop, occlusion, ScreenRect). Own shaders, geometry, particles. Passes (`LayerPass`): Terrain, Opaque3D, Overlay (on the
     ground), Billboard, Text. Order = pass + `Order`. Shaders that include `HlslCommon` (cbuffer `Frame`, register b0: viewProj, earth curvature, elevation, sun, fog) curve and fog like
     the map itself.
  3. **Modules** (behaviour without drawing): `IMapModule` (gestures, taps, UI) made public for custom interaction (e.g. distance measuring).
* 2D things need no GPU layer: XAML elements (HUD, buttons, charts) can sit directly on the `DrawingSurface`. Use layers only for what must live in the 3D scene (depth, curvature,
  fog, occlusion by terrain).

What must change in the code for that (publishing and hardening, not new systems):
1. Make `IRenderLayer`, `GpuContext`, `FrameInfo`, `SceneInfo`, `RenderLayerBase`, `LayerPass` public in a clean namespace (they are `internal` in `MapyCzWpClientRT.Terrain3D` now).
   The move to `MapRender.Engine` is the moment to do it; the RT app gets the same API for free.
2. Device lifecycle: layers get `GpuContext` in the constructor today. Add `OnDeviceCreated(GpuContext)` / `OnDeviceLost()` so a layer never holds a device the renderer may drop
   (resize, suspend). Least tested part in Silverlight.
3. Coordinates and height for the host: stable facade `Map.Projection` (`LatLonToLocal`/`LocalToLatLon`, `GroundHeight(lat, lon)`, `ProjectToScreen`/`ScreenToLatLon`); mostly
   already in `HeightField` and `FrameInfo`.
4. Custom HLSL in Silverlight: `ShaderLibrary` compiles at run time, which SharpDX cannot do there. The native component offers `D3DCompile`; `GpuContext.CreateVertexShader(source, ...)`
   keeps its signature and calls the native compiler inside.
5. Threads (the most important difference): in RT layers run on the UI thread (`CompositionTarget.Rendering`) and `OverlayModel` is documented "UI thread only"; in Silverlight
   `DrawingSurface` calls the frame from the RENDER thread. Contract: layer Update/Draw run on the render thread; host data arrives through a lock or immutable snapshots
   (`OverlayModel` gets a lock and a version counter; layers already take "immutable snapshots").
6. Missing data types in `OverlayModel`: per-vertex colour lines, polygons, labels.

## 5. What the host app has to do (goes into a README checklist)

* Add two references: the library and the native component (native references are not transitive in Silverlight).
* Register `SharpDX.WP8.Interop` in `Package.appxmanifest` (top-level `Extensions`, `windows.activatableClass.inProcessServer`, `SharpDX.WP8.dll`, `ThreadingModel="both"`) and ship
  `SharpDX.WP8.dll` + `.winmd` as content (gotcha 1 in `SILVERLIGHT-DIRECTX.md`).
* Build for ARM/x86, not Any CPU (APPX0505). C++ components use toolset `v120` (VS 2013 installed), the rest MSBuild 14.
* Cache capability: `documentsLibrary` capability with declared file types (`.mcdb`, `.mcjournal`, `.ini`, `.tile` ...) in `Package.appxmanifest` so the shared database in
  `Documents\MapyCzCache` can be reached through the WinRT broker.
* Give the control a memory budget (`MapOptions`): the process is shared with the tracker, accelerometer log, etc. `TerrainMemoryBudget` must take its budget from the host instead of
  assuming the whole phone.

## 6. The shared cache in the Silverlight app

Both apps use `Documents\MapyCzCache` (3 SQLite files, see `PHONE-SHARED-CACHE-PROGRESS.md`). Raw `System.IO` into Public\Documents is refused in Silverlight too (S9 spike,
`0x80070005`); only the WinRT broker works, which is what `TileStore` uses (`IRandomAccessStream`). For Silverlight:
* Build `TileStore` + the VFS (`MapyCzWpSqliteSpike`) a second time as a Silverlight WinRT component (`ApplicationType Windows Phone Silverlight`, same sources). UNTESTED: that
  `Windows.Storage` streams on a Documents-library file work in a Silverlight 8.1 process (expected yes: the broker is the same), and the exclusive-open behaviour between the two apps.
* One owner process at a time: the control must close its stores (`TileDb.CloseAll`-style) when it is unloaded / the host deactivates, and reopen lazily; `Open` returning false must
  leave the map working without cache.
* A new app identity (.xap) does not update the RT installation and cannot read the RT app's LocalFolder: with the shared database the cache is NOT lost.

## 7. Risks / untested (do these as spikes on the 1020 first)

1. Memory cap of a Silverlight app (`TerrainMemoryBudget` assumes hundreds of MB of textures).
2. A real 3D scene through `DrawingSurface` (the spike only drew a trivial scene at ~45 fps), and D2D on a second device at the same time.
3. `GlyphRunAnalysis` from native code with the package's fonts.
4. Suspend/resume and device lost of the `DrawingSurface` (`Disconnect`/`Connect` again? textures still valid?).
5. Control lifecycle: Unloaded/Loaded (navigate away and back) without leaking GPU resources.
6. `TileStore` in Silverlight (6 above).
7. Multi-threaded D2D (only a single-threaded factory was tried).

## 8. Order

1. Move the engine into `MapRender.Engine` and make the layer API public (device lifecycle, projection facade); RT must still build and behave the same.
2. Empty `MapyCzWpSilverlight` library + `.Native` skeleton showing a 3D scene without tiles: the DrawingSurface / memory / fps spike. In parallel the `TileStore` spike (open a
   `.mcdb` from Silverlight, read 100 rows, time it, check exclusivity against the RT app).
3. D2D and DirectWrite in the native component, so tiles and labels are drawn.
4. Finish the control API and a small test host (or the tracker directly). Remove the Silverlight S9 spike from `MapyCzWpClient`.
