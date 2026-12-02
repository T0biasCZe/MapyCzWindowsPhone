# MapyCzWpSilverlight - an embeddable 3D map control for Windows Phone 8.1 Silverlight

`MapyMapControl` is a XAML control that draws the mapy.cz map (vector tiles rendered on the phone, terrain, POI, place names) as a 2D or tilted 3D scene on a
`DrawingSurface`. It is made for **Windows Phone 8.1 Silverlight** apps that cannot be WinRT apps (the typical reason: background GPS logging, which only Silverlight apps get),
but it is a generic map: it reads no sensors, owns no GUI chrome, and lets the host app put its own markers, lines and 3D models on the map.

It is built from the same engine as the WinRT app `MapyCzWpClientRT` (shared project `MapRender.Engine`), so both draw the same map, use the same tile cache and get the same fixes.

Audience of this document: a developer who wants to put the map into another app/solution. Read sections 1-3 to embed it, 4-6 for what it can do, 7-9 for how it works and what to watch for.

* [1. What you get and what it needs](#1-what-you-get-and-what-it-needs)
* [2. Embedding it in another solution](#2-embedding-it-in-another-solution)
* [3. Hello map](#3-hello-map)
* [4. The control: look, gestures, coordinates](#4-the-control)
* [5. API reference](#5-api-reference)
* [6. Recipes - what to use when](#6-recipes)
* [7. How drawing works: layers, overlays, threads](#7-how-drawing-works)
* [8. Data, cache, network, memory](#8-data-cache-network-memory)
* [9. Troubleshooting and limits](#9-troubleshooting-and-limits)

---

## 1. What you get and what it needs

**Features**
* Map from mapy.cz vector tiles (styles `tourist`, `winter`) drawn on the phone, draped over real elevation data; flat 2D (north-up or rotated) or tilted 3D.
* Gestures like the mapy.cz app: pan, pinch zoom (one zoom level per step), two-finger twist, two-finger tilt in 3D, tap.
* Place names, street names, peak labels, POI icons (with a filter by type), lift lines.
* A location dot with accuracy ring and heading arrow, with smoothing and "follow me" - fed by the host.
* Host drawing as data: marker sprites, coloured lines, 3D models/meshes, tappable.
* One shared on-disk cache (SQLite) with the Mapy.cz app, when both are installed.
* Hand-over to the Mapy.cz app (`mapyczrt:` links) and a shared list of apps that use the map.

**Requirements**
| | |
|---|---|
| Target | Windows Phone 8.1 **Silverlight** (class library `TargetFrameworkVersion v8.1`), **ARM only** (x86 and AnyCPU of the native part are not supported). |
| Tools | Visual Studio 2015 (MSBuild 14) with the Windows Phone 8.1 SDK; the native component uses platform toolset `v120` (Visual Studio 2013 build tools installed). |
| GPU | Direct3D 11 feature level 9_3 (the Lumia 1020 and every WP8.1 phone). Shaders are compiled at run time by a native `D3DCompile`. |
| Network | The `ID_CAP_NETWORKING` / `internetClientServer` capability. Tiles, elevation, POI come from mapy.cz unless cached. |
| Storage | Optional but recommended: the `documentsLibrary` capability (shared cache in `Documents\MapyCzCache`). Without it the cache stays private in the app's local folder. |

---

## 2. Embedding it in another solution

### 2.1 What is in the repository

```
MapRender.Shared/              shared project (.projitems): decoder, style, rasteriser, protocols - no platform code
MapRender.Engine/              shared project: terrain, layers, tile streaming, caches, POI, overlay model - UI-free
MapyCzWpSilverlight/           THE LIBRARY  (MapyCzWpSilverlight.dll): the control + Silverlight-specific parts
   lib/SharpDX-2.6.3/{ARM,x86}   SharpDX 2.6.3 (the only SharpDX with a Silverlight build), checked in
   MapyCzWpSilverlight.Assets.targets   package files the map needs (import it in the host)
MapyCzWpSilverlight.Native/    native WinRT component (MapRender.Native.dll + .winmd): DrawingSurface provider,
                               HLSL compiler, Direct2D tile rasteriser, DirectWrite text, SQLite tile store
MapyCzWpSqliteSpike/           sources of the SQLite store, compiled by the native component (keep this folder next to it)
MapyCzWpClientRT/Assets/       MapData (style + symbols), Fonts, Baloons, GpsGlyph - linked into the host by the .targets file
MapyCzWpClient/                a TEST HOST: MapTestPage.xaml(.cs) shows every API call, its csproj/manifests are a working example
```

The projects import each other by **relative paths** (`..\MapRender.Shared\MapRender.Shared.projitems` etc.), so the folders above must stay siblings. The practical ways:
* add this repository to yours as a **git submodule** and add the two projects to your solution, or
* copy the folders side by side next to your solution.

Referencing prebuilt binaries instead of the projects is possible in principle but not tested - the native component must be registered for activation in the host package, which the project
reference does for you. Use the project references.

### 2.2 Step by step

1. **Add the two projects to your solution:** `MapyCzWpSilverlight\MapyCzWpSilverlight.csproj` and `MapyCzWpSilverlight.Native\MapyCzWpSilverlight.Native.vcxproj`. In the solution configuration map the host,
   the library and the native project to **ARM** (the native project has no Any CPU). The library already references the native project.
2. **The NuGet package `Portable.BouncyCastle 1.8.1.3`:** the library references it from `..\packages\...` (the engine has its own TLS for the vector-tile server, which old Windows Phone cannot reach with the
   system stack). Restore it into a `packages` folder next to the library, or change the `HintPath` in `MapyCzWpSilverlight.csproj`.
3. **In the host project add the references:**
   * `ProjectReference` to `MapyCzWpSilverlight.csproj` **and** to `MapyCzWpSilverlight.Native.vcxproj` - native references are not transitive in Silverlight, the host needs its own.
   * the SharpDX 2.6.3 assemblies (they must be in the package even though the library uses them; they are copied from `MapyCzWpSilverlight\lib\SharpDX-2.6.3\ARM`):
     ```xml
     <PropertyGroup><SharpDXDir>$(MSBuildProjectDirectory)\..\MapyCzWpSilverlight\lib\SharpDX-2.6.3\$(Platform)\</SharpDXDir></PropertyGroup>
     <ItemGroup>
       <Reference Include="SharpDX"><HintPath>$(SharpDXDir)SharpDX.dll</HintPath></Reference>
       <Reference Include="SharpDX.DXGI"><HintPath>$(SharpDXDir)SharpDX.DXGI.dll</HintPath></Reference>
       <Reference Include="SharpDX.Direct3D11"><HintPath>$(SharpDXDir)SharpDX.Direct3D11.dll</HintPath></Reference>
       <Reference Include="SharpDX.WP8"><HintPath>$(SharpDXDir)SharpDX.WP8.winmd</HintPath><Implementation>SharpDX.WP8.dll</Implementation></Reference>
       <Content Include="$(SharpDXDir)SharpDX.WP8.winmd"><Link>SharpDX.WP8.winmd</Link></Content>
       <Content Include="$(SharpDXDir)SharpDX.WP8.dll"><Link>SharpDX.WP8.dll</Link></Content>
     </ItemGroup>
     ```
   * **Do not** import `MapRender.Shared.projitems` (or the engine) into the host: the types come from the library, a second copy gives hundreds of CS0436 warnings.
4. **Import the package assets** in the host `.csproj`, before the `Microsoft.Silverlight.CSharp.targets` import:
   ```xml
   <Import Project="..\MapyCzWpSilverlight\MapyCzWpSilverlight.Assets.targets" />
   ```
   It links `Assets\MapData` (style + symbols, 12 MB), `Assets\Fonts`, `Assets\Baloons` and `Assets\GpsGlyph` from `MapyCzWpClientRT\Assets` into your package (the engine reads them as
   `ms-appx:///Assets/...`). If your repository layout is different set `MapAssetsRoot` (with a trailing backslash) before the import.
5. **`Package.appxmanifest`** of the host (the Silverlight 8.1 app has this file as well as `WMAppManifest.xml`):
   ```xml
   <Applications><Application ...>
     <Extensions>
       <!-- Required by documentsLibrary (APPX1627) and by the cache files: only declared file types can be created there. -->
       <Extension Category="windows.fileTypeAssociation">
         <FileTypeAssociation Name="mapyczcache">
           <SupportedFileTypes>
             <FileType>.mcdb</FileType><FileType>.mcjournal</FileType><FileType>.ini</FileType>
           </SupportedFileTypes>
         </FileTypeAssociation>
       </Extension>
     </Extensions>
   </Application></Applications>
   <Capabilities>
     <Capability Name="internetClientServer" />
     <Capability Name="documentsLibrary" />          <!-- shared cache; optional -->
     <!-- <DeviceCapability Name="location" />          only if YOUR app reads the GPS -->
   </Capabilities>
   <Extensions>                                        <!-- the package-level Extensions element -->
     <Extension Category="windows.activatableClass.inProcessServer">
       <InProcessServer>
         <Path>SharpDX.WP8.dll</Path>
         <ActivatableClass ActivatableClassId="SharpDX.WP8.Interop" ThreadingModel="both" />
       </InProcessServer>
     </Extension>
   </Extensions>
   ```
   `WMAppManifest.xml` needs `ID_CAP_NETWORKING` (plus whatever your own app uses; the map itself needs nothing else).
6. **Build for ARM.** Do not build Any CPU (APPX0505). If a build fails with APPX1704 (thousands of errors about `Windows.winmd`) delete the host's `Bin` and `obj` folders: an old copy of
   `Windows.winmd` was copied into the output.

The library's own `Windows.winmd` reference is `Private=false` on purpose - do not "fix" that.

### 2.3 What ends up in the package
`MapyCzWpSilverlight.dll`, `MapRender.Native.dll` + `.winmd`, `SharpDX.dll`, `SharpDX.DXGI.dll`, `SharpDX.Direct3D11.dll`, `SharpDX.WP8.dll` + `.winmd`, `BouncyCastle.Crypto.dll`, and under `Assets\`: `MapData`, `Fonts`,
`Baloons`, `GpsGlyph` (~14 MB).

---

## 3. Hello map

XAML (any page, the control fills its parent):

```xml
<phone:PhoneApplicationPage ...
    xmlns:map="clr-namespace:MapyCzWpSilverlight;assembly=MapyCzWpSilverlight">
  <Grid>
    <map:MapyMapControl x:Name="Map" />
    <!-- your own XAML (buttons, HUD, charts) can simply sit on top of it -->
  </Grid>
</phone:PhoneApplicationPage>
```

Code:

```csharp
Map.CenterOn(50.0755, 14.4378, 14);   // Prague, zoom 14 (the terrain around it is loaded)
Map.Is3D = true;                      // tilted view; false = straight down
Map.MapStyle = "winter";              // optional: "tourist" (default) or "winter"
```

That is all that is needed to show a map; the first launch needs the network (afterwards the cache serves the area).
`MapTestPage` in `MapyCzWpClient` is a complete page that uses every call below.

---

## 4. The control

**Look.** The control is a `UserControl` whose content is a `DrawingSurface`; the picture is drawn by Direct3D at the phone's physical resolution (768x1280 on the Lumia 1020) and shown by
the compositor, so XAML elements can sit on top. Map text and lines have the size the map style gives them (one map-tile pixel = one screen pixel times the internal tile scale 1.5).

**Gestures** (all raise nothing - the map just moves; read `Zoom`, `RotationDegrees`, `GetCenter` when you need the state):
| Gesture | Effect |
|---|---|
| one finger drag | pan. Switches `FollowPosition` off (event `FollowChanged`). |
| two-finger pinch | zoom, **one level per ~25 % change of the finger distance** (the map is drawn at integer zoom levels, no continuous zoom) |
| two-finger twist | rotate the map around the point between the fingers. Switches `FollowHeading` off. |
| two fingers moving up/down together (3D only) | tilt. Decided once per gesture from the first clear movement, so a sloppy pinch cannot tilt and a tilt cannot zoom. |
| tap | event `MapTapped` with what is under the finger (POIs, peaks, your tappable markers) |

**Coordinates and the view.** The view is: centre (lat/lon), integer `Zoom` 1..20, `RotationDegrees` (clockwise, 0 = north up), and in 3D a `PitchDegrees` (angle below the horizon, 90 = straight down;
limits 8..89). Zoom 14 shows a city district, 17 streets. 2D mode is orthographic and straight down; 3D is perspective with the terrain exaggerated 1.5x.

**What you see in the first seconds.** The surface appears at once (sky colour), the elevation of the 3x3 block of tiles around the centre loads (network or cache), then the map textures stream in:
a coarse level first, then the sharp one. `IsReady` turns true when the first complete picture is on screen; `IsBusy` is true while tiles are loading (good for a spinner).

---

## 5. API reference

Namespaces: the control and its helpers are in `MapyCzWpSilverlight`; data types keep the engine's historical names:
`MapyCzWpClientRT.Terrain3D` (`OverlayModel`, `MapMarker`, `MapLine`, `MapModel`, `MapMesh`, `OverlayTexture`, `TerrainPickInfo`, `PoiCategory`, `PoiTypeInfo`),
`MapyCzWpClientRT.Platform` (`MapyCzLink`, `AppRegistry`, `RegisteredApp`, `AssetImages`), `MapyCzWpClientRT.Core` (`CompassQuality`, `MapStyleSettings`).

### 5.1 View
| Member | Meaning |
|---|---|
| `void CenterOn(double lat, double lon, int zoom = 14)` | go there; loads the terrain around it |
| `void GetCenter(out double lat, out double lon)` | current centre |
| `int Zoom` | integer zoom (read only); `ZoomIn()` / `ZoomOut()` change it by one |
| `double RotationDegrees` (get/set), `void ResetRotation()` | rotation, clockwise; reset = north up |
| `bool Is3D` | tilted perspective view instead of straight down |
| `double PitchDegrees` (get/set) | tilt in 3D, clamped to 8..89 |
| `bool IsReady`, `bool IsBusy` | first picture complete / tiles still loading |

### 5.2 What is drawn
| Member | Meaning |
|---|---|
| `bool DrapeMap` | the vector map over the terrain (default true). False: plain elevation colours (fast, no tiles) |
| `bool PlaceNames` | street, place and peak names (default true) |
| `bool Poi` | POI icons (default true) |
| `bool Shading` | relief shading of the map (default true) |
| `string MapStyle`, `static IList<string> AvailableMapStyles` | `"tourist"` / `"winter"`; switching restarts textures, labels and POI. Stored in the app's local settings (`MapStyleSettings`), so a style set before the first frame is the one that loads. |
| `void ReloadMap()` | restart textures/labels/POI (after you changed `MapStyleSettings` yourself) |
| `void ShowPoiCategories(PoiCategory c)` | only these POI groups (flags): `Lifts, SkiRuns, Peaks, Food, Accommodation, PublicTransport, Viewpoints, Huts, SkiAreas, Parking, Health`. Icons and lift lines. |
| `void ShowAllPoi()` | remove the filter |
| `Func<long,bool> PoiTypeFilter` | your own filter on the server's POI type id (runs on worker threads: keep it fast and pure) |
| `IList<PoiTypeInfo> GetSeenPoiTypes()` | the POI types that arrived so far: id, count, sample title - to find the id of something no group covers |

The category groups cover the type ids seen in real responses (the server publishes no name list), so a group is not guaranteed to be exhaustive; use `GetSeenPoiTypes` + `PoiTypeFilter` for the rest.

### 5.3 The user's position (fed by the host)
The control **never reads the GPS or compass** - your app already owns the sensors (and in a background-GPS app a second reader would fight for them). You forward what you have:

| Member | Meaning |
|---|---|
| `void UpdatePosition(lat, lon, accuracyMeters, speedMps = -1, courseDegrees = -1, DateTimeOffset? timestamp = null)` | one fix. Any thread. `timestamp` = when the receiver measured it (`Geocoordinate.Timestamp`); repeats of the same timestamp are ignored. Speed/course negative = none. |
| `void UpdateHeading(double degrees, CompassQuality quality = Unknown)` | compass heading (clockwise from north). The first call switches the marker to the glyph with a heading arrow; quality `Approximate`/`Unreliable` tints it purple/red. |
| `void ClearPosition()` | no position (location off): dot and ring disappear |
| `bool SmoothPosition` | glide between fixes (default) or jump |
| `bool FollowPosition` | keep the view on the position. Setting true snaps to it; a pan switches it off, zoom does not. |
| `bool FollowHeading` | while following, turn the map so the direction of travel points up (90 deg/s, ignores changes under 5 deg). A twist switches it off. |
| `double FollowAnchorFraction` | where down the control the followed position sits, 0.1..0.9 (default 2/3, so more of the way ahead is visible) |
| `event EventHandler FollowChanged` | a gesture switched following off - update your "centre on me" button |

Drawn: a dot at the smoothed position, a ring of the reported accuracy (blue, yellow above 200 m, red above 400 m, clamped to one screen diagonal), the heading arrow, grey after 10 s without a fix.

### 5.4 Events and hit testing
`event EventHandler<MapTapEventArgs> MapTapped` - `X`,`Y` (DIP, relative to the control), `Picks` (`IList<TerrainPickInfo>`, nearest first, within a 9 mm radius; empty for a tap on bare map), `Handled` (set it to stop the control's own reaction to the tap).
`TerrainPickInfo` has `Title`, `Subtitle`, `IsPeak`, `PoiId`, `Source`, `Lat`, `Lon`, `IconId`. For your own markers (`Tappable = true`) `Source == "marker:" + setName` and `PoiId == marker.Id`.

### 5.5 Drawing your own things
| Member | Meaning |
|---|---|
| `OverlayModel Overlays` | the data model of everything the host draws (section 7.3) |
| `void PostToRenderThread(Action work)` | **run your changes of `Overlays` in here** - the model is not thread-safe (section 7.4) |

### 5.6 Other apps and shared state
| Member | Meaning |
|---|---|
| `bool OpenPoiInMapyCz` | tapping a POI icon opens that place in the Mapy.cz app (`mapyczrt:place?...`). Default false. A `MapTapped` handler can veto with `Handled`. |
| `Task<bool> OpenInMapyCzAsync(TerrainPickInfo pick)` | the same, for a pick you chose yourself. False when the pick has no place id (peaks, your markers) or the launch failed. |
| `string MapyCzPackageFamilyName` | the Mapy.cz app's package family name; with it a missing app sends the user to exactly that app in the Store (Windows Phone 8.1 cannot ask whether a handler is installed) |
| `Task<bool> EnableMapyCzLinkIfInstalledAsync()` | looks for Mapy.cz in the shared app list; if found sets the family name and `OpenPoiInMapyCz = true` |
| `static Task<List<RegisteredApp>> GetRegisteredAppsAsync()` | the apps that registered in the shared folder |
| `bool RegisterApp`, `string AppName` | whether/under which name this host writes itself into the shared list when the control loads (default true / assembly name) |

`MapyCzLink` (static): `BuildPlace(poiId, source, title, lat, lon)`, `BuildMap(lat, lon, zoom)`, `TryParse(Uri)`, `LaunchAsync(Uri, familyName)` - the link format is `mapyczrt:place?id=..&source=..&title=..&lat=..&lon=..` and
`mapyczrt:map?lat=..&lon=..&zoom=..`. Any app can launch them with `Launcher.LaunchUriAsync`.

### 5.7 Diagnostics
`string Diagnostics` - native surface counters (connects, frames, sizes, disconnects) plus the renderer line (frame count, fps, feature level, idle interval, loading status, tree/triangle/POI counts, last error).
Show it in a TextBlock refreshed once a second while developing. Detailed log lines go to `Debug.WriteLine` with the prefix `[T3D ...]` (Visual Studio Output window).

---

## 6. Recipes

**Show a map and nothing else:** `CenterOn`, done. Turn off what you do not need to save work: `PlaceNames = false; Poi = false;` (or `DrapeMap = false` for bare terrain).

**Track a moving user (navigation / tracker):**
```csharp
// in your GPS callback (any thread)
Map.UpdatePosition(c.Latitude, c.Longitude, c.Accuracy, c.Speed ?? -1, c.Heading ?? -1, c.Timestamp);
// in your compass callback
Map.UpdateHeading(r.HeadingTrueNorth ?? r.HeadingMagneticNorth, quality);
// the "centre on me" button
Map.FollowPosition = true;                  // add FollowHeading = true for a heading-up map
Map.FollowChanged += (s, e) => centreButton.IsChecked = Map.FollowPosition;
```

**A recorded track coloured by speed** - lines are data; a set is replaced as a whole:
```csharp
var lines = new List<MapLine>();
foreach (var seg in segments)                     // one MapLine per colour run
    lines.Add(new MapLine { Lat = seg.Lat, Lon = seg.Lon, Width = 5, R = seg.R, G = seg.G, B = seg.B, A = 1,
                            CasingWidth = 8, CasingR = 0, CasingG = 0, CasingB = 0, CasingA = 0.6f });
Map.PostToRenderThread(() => Map.Overlays.SetLines("track", lines));
// Map.PostToRenderThread(() => Map.Overlays.RemoveLines("track"));
```

**Pins that can be tapped:**
```csharp
int[] argb = ...; // straight-alpha ARGB pixels of your pin image (or load a PNG: await AssetImages.LoadAsync("ms-appx:///Assets/pin.png") -> SpriteImage {Width,Height,Pixels})
Map.PostToRenderThread(() =>
{
    Map.Overlays.DefineTexture(new OverlayTexture { Id = "pin", Width = w, Height = h, Argb = argb, AnchorX = w / 2f, AnchorY = h });   // anchor = the pixel that sits on the position
    Map.Overlays.SetMarkers("pins", new List<MapMarker> { new MapMarker { Texture = "pin", Lat = lat, Lon = lon, Tappable = true, Id = 42, Title = "Hut" } });
});
Map.MapTapped += (s, e) => { var p = e.Picks.FirstOrDefault(x => x.Source == "marker:pins"); if (p != null) { /* p.PoiId == 42 */ e.Handled = true; } };
```

**Only ski infrastructure, in the winter style:** `Map.MapStyle = "winter"; Map.ShowPoiCategories(PoiCategory.Lifts | PoiCategory.SkiRuns);`

**Open a tapped POI in the Mapy.cz app when it is there:** after start-up `await Map.EnableMapyCzLinkIfInstalledAsync();` (sets `OpenPoiInMapyCz`). Or do it yourself: `MapTapped` -> pick -> `await Map.OpenInMapyCzAsync(pick)`.

**A 3D vehicle / object:** define a `MapMesh` (triangle list with texture slots, optional skinning) with `DefineMesh`, then `SetModels("set", new List<MapModel>{...})` with position, heading, scale and an on-screen minimum size.
The Mapy.cz app's navigation vehicles (`NavigationVehicleModule`, `.mdl` files) are a full example.

**HUD, buttons, charts:** plain XAML on top of the control. Use the map's layers only for what must live in the 3D scene (depth, earth curvature, fog, occlusion by terrain).

---

## 7. How drawing works

### 7.1 The pipeline
One frame, on the surface's **render thread**: the control's `OnFrame` -> `SurfaceRenderer.Draw` -> `TerrainRenderer.Render`. The view (centre, zoom, rotation, pitch) becomes an orbit camera
(`TerrainCameraState`): target point on the ground, distance chosen so one map tile pixel is one screen pixel, yaw = -rotation, orthographic in 2D.

The renderer owns the device, the frame description (`FrameInfo`: camera, matrices, viewport, frustum test, projection helpers) and a **list of layers**. Every frame:
1. `Update` of every layer, in the order the layers were added (CPU work; a layer that depends on another's result is added after it);
2. `Draw` of the enabled layers in **pass order**, then by the layer's own `Order`:

| Pass | State | Built-in layers |
|---|---|---|
| `Terrain` | opaque, depth test + write | terrain mesh (streaming quadtree, z8..z20) with the draped map texture |
| `Opaque3D` | opaque, depth test + write | reserved for opaque 3D objects standing on the ground (no built-in layer uses it yet) |
| `Overlay` | alpha blended, depth test, no write | lines laid on the ground: POI lines (lifts), host lines (`MapLine`); and the 3D models (`MapModel`, own depth handling) |
| `Billboard` | alpha blended, depth test | camera-facing sprites: POI icons, peak labels, markers (`MapMarker`, the location dot) |
| `Text` | screen space, no depth, always last | place and street names |

A layer owns its shaders, buffers and GPU state; data reaches it from worker threads as **immutable snapshots** that the layer swaps in during `Update`. The earth's curvature, fog and sun are in one constant
buffer every shader shares, which is why host overlays curve and fade with the map.

### 7.2 Which map tile is drawn (zoom model)
`MapTextureManager` decides per terrain node which map-tile level to draw: the one whose texel density matches the screen (the style sets the threshold: tourist 0.71, winter 1.0 texels per pixel).
At high zoom a **coarse level (z13) is requested first** as an underlay, then the sharp tiles; a tile that is already good enough is never replaced, and nothing coarser is shown over something sharper.
Tiles are rendered by the phone itself (vector data -> pixels, on the GPU through Direct2D, falling back to the CPU rasteriser) and cached.

### 7.3 Host drawing as data: `OverlayModel`
The host-facing "layer system" is the **overlay model** - plain data, no GPU code. It is owned by the control (not the renderer), so it survives the renderer being rebuilt (device loss, suspend). Contents:

| Data | Methods | Drawn by | Notes |
|---|---|---|---|
| sprites (`OverlayTexture`: id, size, straight-alpha ARGB, anchor pixel) | `DefineTexture` | | shared pool for markers and meshes |
| marker sets (`MapMarker`) | `SetMarkers(set, list)`, `RemoveMarkers(set)` | Billboard pass | lat/lon, sprite id, screen rotation, scale, lift, `Tappable`, `Id`, `Title` |
| line sets (`MapLine`) | `SetLines(set, list)`, `RemoveLines(set)` | Overlay pass | lat/lon or local x/z arrays, screen-space width, colour, optional casing, optional `Pick` |
| meshes (`MapMesh`) | `DefineMesh` | | triangle list in metres, 12 floats/vertex, submeshes with a texture slot and opacity, optional bone skinning + animation frames |
| model sets (`MapModel`) | `SetModels(set, list)`, `RemoveModels(set)` | Overlay pass (model layer) | lat/lon, heading, scale, minimum on-screen length, trailers (train cars), animation, reflection speed |

A **set** is a name; setting it replaces its content wholesale, removing it clears it. Sets are drawn in the order they were first created. Line sets are re-meshed when `LineVersion` changes; markers are read fresh every frame.
Not in the model yet: per-vertex coloured lines (a track coloured by speed needs one `MapLine` per colour run today), filled polygons, free 3D text.

### 7.4 Threads (the one contract you must keep)
* The frame - every layer's `Update`/`Draw` and every read of `OverlayModel` - runs on the **render thread** of the `DrawingSurface`.
* Everything else (property setters, gestures, events) is the **UI thread**; position and heading updates may come from any thread.
* `OverlayModel` is **not thread-safe**. Change it only inside `Map.PostToRenderThread(() => ...)` (executed at the start of the next frame). Do not hold references to its internal lists.
* Setters of the control are safe from the UI thread; they only leave a message that the next frame picks up. Do not call the control from the render thread.
* Event `MapTapped`, `FollowChanged` are raised on the UI thread.

### 7.5 Custom layers - the current state
The engine's layer interface (`IRenderLayer`: `Name, Pass, Order, Enabled, Busy, SetScene, ReleaseScene, OnMapReloaded, Update(FrameInfo), Draw(GpuContext, FrameInfo), Describe`; helper base `RenderLayerBase`;
`GpuContext` for device, states and buffer helpers; `HlslCommon` shader include for the shared frame constants) is what every built-in layer implements, and a new layer is added with `TerrainRenderer.AddLayer`.
**These types are `internal` today and the control has no `AddLayer`**, so an embedding app cannot write its own GPU layer yet - markers, lines and models through `OverlayModel` cover most needs. The planned public form (see
`br4-research/PHONE-SILVERLIGHT-PORT-PLAN.md`, section 4) is: public types in a clean namespace, `OnDeviceCreated/OnDeviceLost` for device lifetime, `Map.AddLayer(layer, pass, order)`,
a coordinate facade (`LatLonToLocal`, `GroundHeight`, `ScreenToLatLon`) and the render-thread contract above. If you need that, say so - the work is publishing and hardening, not a new system.

### 7.6 Device lifetime
The `DrawingSurface` owns the Direct3D device and may disconnect it (screen lock, Start button, page navigation away). The control handles it: the renderer drops its GPU objects, the loaded terrain (CPU data) and your `Overlays`
stay, and the next connection rebuilds everything and re-uploads. Lock/unlock and navigation round trips are verified on a device; each shows up as one more `disconnect` in `Diagnostics`.

---

## 8. Data, cache, network, memory

**Cache.** Rendered tiles, source tiles and POI blocks are kept in three SQLite files (`rendered_v6.mcdb`, `source.mcdb`, `poi.mcdb`) in `Documents\MapyCzCache`, **shared with the Mapy.cz app** and any other host.
They are reached through the WinRT file broker (the only way into Documents from Silverlight), which is why the capability and the declared file types matter. Without `documentsLibrary` the files live in the app's
local folder instead. A tile cached by one app is a hit in the other.
**Only one process can have a database open at a time** (exclusive locking, for speed): if the Mapy.cz app is running, the host opens no cache and works from the network (and the other way round).
The app list lives in the same folder (`settings.ini`, section 8.4).

**Network.** Elevation tiles (z13, 3x3 block around the centre, re-loaded when the view moves more than 120 km away), vector map tiles, POI blocks and icons - all from mapy.cz hosts. The vector-tile server needs a modern TLS
suite, so the engine carries its own (BouncyCastle). First view of an area needs the network; revisits are served from the cache.

**Style files.** `Assets\MapData` holds the two styles and their symbols (it is the same data as the Mapy.cz app; they are not downloaded).

**Memory.** The number of map textures and terrain meshes kept on the GPU is limited by a budget (`TerrainMemoryBudget`). It tries to read the OS limit through `Windows.System.MemoryManager`; when that is not available in Silverlight it
falls back to fixed numbers (110 textures, 480 nodes). The host cannot set the budget yet (planned: `MapOptions`) - measure your app's total with the map open (`DeviceStatus.ApplicationCurrentMemoryUsage`) before you rely on it.

**Frame rate and battery.** A running map draws every frame while you touch it. After 10 s without input it drops to 5 fps, after 20 s with nothing loading to 2 fps (a gliding location dot or a heading-follow turn keeps it at 20 fps);
a touch, a position update or any setter wakes it within ~10 ms. Remove the control from the page (or navigate away) to stop drawing completely.

### 8.4 The shared app list
Every app that uses the map writes one line into `Documents\MapyCzCache\settings.ini` when it starts: `app.<package family name>=name=..&ver=..&scheme=..&seen=<UTC>`.
The Mapy.cz app registers with scheme `mapyczrt`; a host registers itself when the control loads (`RegisterApp`). `AppRegistry.ReadAll/FindHandler(scheme)` (and the control's `GetRegisteredAppsAsync`) read it.
It lists apps that **have run** on the phone - Windows Phone 8.1 has no API to list installed packages and no uninstall hook, so an uninstalled app keeps its line; `LastSeenUtc` tells how old it is.
Two apps writing at the same moment can collide on the file; every app rewrites its line at each start, so it heals itself.

---

## 9. Troubleshooting and limits

| Symptom | Likely cause |
|---|---|
| Blank blue/grey surface that never changes, `Diagnostics` shows `connect hr 0x...` | the native component is not registered/loaded: check the host references **both** the library and the native project, builds for ARM, and `SharpDX.WP8.Interop` is registered in the manifest |
| App does not start / activation error | `SharpDX.WP8.dll` / `.winmd` missing from the package, or Any CPU build |
| Sky colour only, no terrain, status says "loading elevation ..." forever or "no elevation data could be loaded" | no network, or the `internetClientServer` capability is missing |
| Terrain but a flat colour ramp instead of the map | `DrapeMap` is off, or the style files are missing from the package (`Assets\MapData` - check the `.targets` import) |
| No names | `PlaceNames` off; fonts missing (`Assets\Fonts`). The log line `[DirectWriteGlyphRasterizer] font file ... not opened` means the system font is used instead. |
| Tiles take long to appear | the native tile rasteriser could not be created and the CPU rasteriser is used (log `map tiles: ... CPU rasteriser`); or the cache is not shared and the database is held by another app |
| `Windows.winmd` APPX1704 flood | stale `Bin\`/`obj\` of the host; delete them |
| CS0436 warnings, duplicate types | the host imports `MapRender.Shared`/`MapRender.Engine` directly; remove those imports |
| Exceptions about threads when you touch `Overlays` | you changed it off the render thread: use `PostToRenderThread` |
| Cache not shared / DB busy | the other app holds it (one process at a time), or `documentsLibrary` / the file types are not declared |

**Limits today:** ARM only; Silverlight 8.1 host only (the WinRT app uses the same engine through its own XAML host); no public custom-layer API (7.5); no host memory budget API; the map data and the servers belong to
mapy.cz - check the terms of use of the data for your application; `Terrain3D`-style namespaces (`MapyCzWpClientRT.*`) are the engine's historical names and will move when the public API is cleaned up.

**Where to look in the code:** `MapyCzWpSilverlight/MapyMapControl.cs` (control + gestures), `SurfaceRenderer.cs` (view -> camera, render thread, options), `LocationLayer.cs` (position marker),
`Platform/TileGpu.cs` + `MapyCzWpSilverlight.Native/TileRasterizer.cpp` (GPU tiles), `TextRenderer.cpp` (text), `MapSurfaceHost.cpp` (DrawingSurface provider),
`MapRender.Engine/Terrain3D/` (renderer, layers, streaming), `MapRender.Engine/Terrain3D/Overlays/OverlayModel.cs` (host data), `br4-research/PHONE-SILVERLIGHT-PORT-PLAN.md` (design history and status).
