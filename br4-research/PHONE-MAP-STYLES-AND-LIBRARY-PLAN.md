# Plan: map styles (winter), sprite download, layers UI, reusable renderer

Research done 2026-11-13. Nothing implemented yet. Every server fact below was checked against the live server
from the PC.

## 0. Findings that change the plan

1. **The server serves the styles, the sprites and the list of styles.** All under `https://vectmap.mapy.cz/wasm/styles/19/108/`:
   - `map/map_winter.xml` (1.99 MB), `map/map_tourist.xml` (5.19 MB): the full style files.
   - `stylesets/sets.xml`: the list of styles. Currently tourist, base (Zakladni), winter, ophoto (aerial), traffic (Dopravni),
     geography, empty. Each has a Czech and an English name and attributes. This is the list for the layers panel.
   - `map/symbols/<key>` (no extension) returns the sprite PNG. A bundled sprite is byte-identical to the downloaded one.
     `kruh-sjezdovka-cerna50-50-92ad2e06` (winter only) downloads fine. (Note: `.../symbols/symbols/<key>.png` is a 500; the
     bundle's folder name is not the URL.)
2. **Winter and tourist use the same tile data today.** The server's current `map_winter.xml` has `<source url=".../tiles/19/">`,
   the same as tourist, and the data type ids match (72, 208 appear in both styles; checked). The `tiles/30` in your copy of
   `map_winter.xml` is an older capture. So with the server's winter file: no new tile decoding, and the raw tile cache can be shared.
   (If you keep your copy, it needs `tiles/30`; tiles 20-30 are all still served and decode with the same container format, but the type ids
   differ per revision, so a style must always be paired with its own revision.)
3. **Most sprites are already missing in the existing app.** Only 29 sprite PNGs are bundled. The tourist style references 165,
   so 136 of them silently do not draw (`GetSpriteBytes` returns null for anything not bundled). Winter references 146, 123 not
   bundled, 34 not in tourist. The "error on a new icon" you saw is this. Downloading sprites fixes the tourist map too.
4. **The POI set depends on the style.** The style set says `poiSets` 3 for tourist and 7 for winter. The `/poiagg` lookup sends
   `mapsetId` (3 today). Winter needs 7, and the POI block cache key has to include it (otherwise winter shows tourist POIs).
5. **The 3D shading table is identical in the winter style** (`has_5`..`has_16`), so hard-coding it is fine, as you said.

## 1. Sprite auto-download (small, worth doing first)

- `RTTileStore.GetSpriteBytes(key)` becomes: bundled -> memory -> disk cache -> download -> cache. Sprite keys contain a content
  hash, so a cached sprite never expires. New cache kind `sym` in `SourceTileDiskCache`.
- Do not use the current `ReadCached` for the network step: it stores a null result forever, so one network failure would hide
  the sprite for the whole session. Failed keys are remembered for ~10 minutes only.
- Prefetch: when a style loads, list every `resf:///symbols?key=` in it and download the missing ones in the background (about
  130-150 files, ~100-200 KB in total). Tiles then never wait on a download. The on-demand path is the fallback for keys a newer
  style adds.
- Effort: about half a day. The bundled 29 stay as an offline fallback; no other change.

## 2. Winter style (moderate)

- **Style file:** keep the bundled tourist (offline start). Others are downloaded from `styles/19/108/map/map_<id>.xml` the
  first time they are chosen, saved in LocalFolder, refreshed now and then. Parsing takes about 2 s on the phone (tourist 5 s).
  The tile revision comes from the style's own `<source url>` instead of the hard-coded `"19"` in `RTTileStore`.
- **Cache keys (your idea):** style id appended at the end, nothing for tourist, so existing caches stay valid.
  - `DiskTileCache` (rendered tiles + label candidates): `z_x_y_scale` + `_winter`.
  - `RTTileStore` memory cache keys and `PoiGridCache`: the same suffix (the POI one also because the mapset differs).
  - `SourceTileDiskCache` raw tiles (`vec`) and terrain: unchanged, shared, as long as the revisions match.
- **POIs:** `PoiLookupOptions.MapsetId` from the style set (`poiSets`: 3 / 7).
- **Not covered:** the ski-track status overlay ("Stav behkarskych stezek") is a raster overlay (`[overlayUrl]`); not planned.
- **Applying a switch:**
  - 3D page: a `ReloadMap()` on the renderer (cancel the map streamer, free the map textures, new streamer + label system with the new
    style). The old picture stays until the new style has parsed.
  - Old 2D map: the style is read when the map page is entered, so a switch applies on next entry.
- Effort: about 1.5 days, mostly the cache keys and the reload path.

## 3. Layers button (UI, app level, not in the renderer)

- A `MapLayersControl` in `Controls/`, top-left, in the style of the mapy.cz "Zmenit mapu" button. Collapsed: layers icon + current
  style name. Open: a row with the 3D on/off switch (replaces the current 3D icon on the test page) and the list of styles with the
  thumbnails (`turisticka-large.png`, `zimni-large.png`, `letecka-large.png`; 144x96 each, to go into Assets).
  Styles the renderer cannot draw yet (aerial, traffic, base...) are listed from `sets.xml` but greyed out, or hidden for now.
- It raises `StyleChanged` and `Mode3DChanged`; the host page calls the renderer. The renderer knows nothing about the panel.
  The choice is saved in a small `MapStyleSettings` (like `HillshadeSettings`).
- Effort: about 1 day.

## 4. Reusable renderer (shared project: easy; library: more work)

What the 3D renderer depends on outside `Terrain3D/` (checked by `using` and type usage):
`RTTileStore`, `MapyHttpClient`, `RTImageDecoder`, `DirectWriteGlyphRasterizer` (Platform); `DiskTileCache`, `SourceTileDiskCache`,
`CacheSizeLedger`, `HillshadeBaker`/`ElevationTileCache` (Modules/Renderer); `PoiGridCache`, `PoiIconCache` (Modules/Poi);
`TileScaleSettings` (Core). About 20 files, ~20k lines including Terrain3D (8.4k). No dependency on pages, the module host, the
bus or the 2D modules. `MapRender.Shared` and `MapRender.D3D` are already shared projects imported by the app, so the pattern exists.

| | Shared project (`.shproj`) | Class library |
|---|---|---|
| Effort | 1-2 days | 3-5 days |
| What it takes | New `MapRender.Wp81` shared project; move Platform + the caches + `Terrain3D/`; rename the namespace | Same, plus a public API (`internal` types are used by the page through a launcher), project references, packaging of content |
| Consumers | Source-compiled into each app (needs the same SharpDX references) | Reference one DLL |
| Fits "just link a project" | Yes | Yes, but heavier |

- **Decoupling needed either way:** the four settings classes (`TileScaleSettings`, `CacheSizeSettings`, `ProxySettings`, the new
  style setting) become one `MapRenderOptions` object set by the host app (tile scale, cache folder, cache sizes, proxy, style id).
  `Terrain3DLog` and the crash log become a log callback.
- **Assets are the catch:** neither project type can carry package assets. The consumer's package must contain `Assets/Fonts` (6 fonts) and
  the bundled style. With sprite download in place, the bundled sprites become optional, and fonts/styles can also be downloaded
  (`styles/17/108/fonts/` exists), so the consumer app would need nothing but the code. (Whether you want to redistribute those fonts
  is your call.)
- **Platform:** this all assumes the ski tracker is also a Windows Phone 8.1 (RT) app. For another Windows target the SharpDX
  rendering code is portable, but the storage/`ms-appx`/`ApplicationData` parts would need small shims.
- **Recommendation:** do sections 1-3 first (they remove the cache/asset coupling anyway), then make the shared project; keep the
  library for a day when there is a second consumer that cannot take source.

## Order

1 sprites -> 2 style/caches/POI mapset -> 3 layers button + reload -> 4 shared project.

## 5. Update 2026-11-13: the ski tracker is Silverlight 8.1, and a shared cache outside the app sandbox

### 5.1 Reusing the renderer in a Silverlight 8.1 app: not viable as it stands
- `PHONE-APP-PLAN.md` already settled this: SharpDX cannot be referenced from a Silverlight 8.1 project at all ("permanently blocked", NuGet
  refuses it; the working `net45` build only loads in the WinRT `wpa81` model), and the renderer sits in a WinRT XAML `SwapChainPanel`.
  Silverlight draws D3D through `DrawingSurface` and needs a native (C++) component behind it. A shared project would not compile there.
- Realistic options: (a) move the ski tracker to the WinRT model (same OS; the shared project then works as planned); the UI is a port job,
  not a rewrite of the logic; (b) keep Silverlight and only share non-visual pieces (tile fetching/caching) through the shared cache below;
  (c) a native C++ renderer for Silverlight: not worth it.

### 5.2 One tile cache for all apps, in Public Documents, written with plain file APIs
Doable in principle, but it needs a spike on the device first. I cannot verify the interop-unlock behaviour from here.
- **Unverified (spike first):** (1) which manifest capability the interop unlock expects for a WinRT app (the Silverlight one is
  `ID_CAP_INTEROPSERVICES`); (2) whether the WinRT profile exposes `System.IO.File` or only P/Invoke (`CreateFile2`/`ReadFile`/`WriteFile`/
  `FindFirstFile` from `kernel32`); (3) the real path (`C:\Data\Users\Public\Documents` on the device vs `C:\Users\Public\Documents`);
  (4) that both apps can read and write there (ACLs). A one-hour test app answers all four. A Silverlight app has no P/Invoke, so it would
  use `StorageFile.GetFileFromPathAsync` with the capability, if that is allowed.
- **What to share:** the raw, style-independent data: br4 vector tiles, terrain/elevation tiles, POI icons, sprites, POI blocks (add
  `mapsetId`). That is the bulk of the 400 MB. Rendered tiles depend on style, scale and renderer version; keep them per app.
- **What must change:** `DiskTileCache`, `SourceTileDiskCache`, `PoiIconCache`, `PoiGridCache` and `CacheSizeLedger` keep an in-memory index
  plus an index file per app and enumerate through `StorageFolder` (14 s for ~1000 files, as noted in the code). A shared cache needs:
  one file per tile, with a format version in the folder name; write to a temp name then rename (a reader never sees half a file);
  no shared index file (build the index from a directory scan; the Win32 scan is far faster than `StorageFolder`); size and eviction from
  file timestamps, run by whichever app notices the limit; tolerate a file vanishing between listing and reading.
- **Effort:** a thin `CacheFs` layer (read, write, delete, list) with an implementation for the sandbox and one for the shared folder:
  about 1-2 days after the spike, and the same layer serves both apps. Fallback: if the capability does not work, keep the sandbox
  implementation (one setting).
