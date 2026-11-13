# MapyCzWpClientRT — phone app architecture and structure plan

Companion to `RENDERER-PLAN.md` (the canonical renderer plan). That file says *how the map is
drawn*; this file says *how the app around it is put together* so that navigation, search,
place detail and whatever comes later can be added without turning the map page into a
3000-line junk drawer.

**Status:** the platform fork is settled. **`MapyCzWpClientRT`** — the WinRT "Windows Phone
Store apps 8.1" host (`TargetPlatformIdentifier=WindowsPhoneApp`, moniker `wpa81`, sln GUID
`{94F9EFA0-E70B-4B39-888D-10B66ABCD126}`) — is the host everything below is built on. All Phase P
spikes (S1-S8, including S6/S7 real DirectX + XAML compositing) now PASS on it in the emulator;
nothing has run on real hardware yet.

`SpikePageRT.xaml` is the throwaway spike harness for this host and is kept in the repo as a
device smoke test. **`MapyCzWpClient`, the original Silverlight WP8.1 host** (`Target
FrameworkIdentifier=WindowsPhone`, `SilverlightVersion=v8.1`, sln GUID
`{39F96DED-FF39-4823-9C6A-9037B1A832B9}`), is kept around only as spike history — S6/S7 are
permanently blocked there (SharpDX cannot be referenced into that app model at all, confirmed
both by inspecting the `.nupkg` contents and by NuGet's own installer refusing it from the VS
GUI), and since RT now passes everything Silverlight passes plus DirectX, there is no remaining
capability where Silverlight wins. Nothing new should be built there; see the S6/S7 section below
for the full mechanism if this history is ever needed again.

**Why RT won.** `MapyCzWpClientRT`'s SharpDX/DirectX pipeline is a confirmed PASS — real
production `HillshadeRenderer`, real shader compiled at runtime, real device, real XAML
compositing over a live, animating D3D surface (screenshot-verified). Its bundled-font mechanism
(S3) is also a confirmed PASS — the earlier "identical to system font" readings across three
`FontFamily` URI variants were a false alarm (the spike button had never actually been tapped, so
the preview never updated), not a real platform gap. Full account of both, including the three
real DirectX bugs that had to be fixed along the way, in `PHONE-SPIKE-RESULTS.md`.

**Still open:** real-hardware confirmation for S2/S4/S5/S6/S7 — everything so far is emulator
functional-correctness only. Frame time, GPU driver behavior, and memory headroom on a real phone
are unmeasured, and the emulator's D3D feature-level readback (`Level_9_3`) is not evidence of
running on real hardware rather than WARP — see the caveat in `PHONE-SPIKE-RESULTS.md`. S5's
emulator-measured 815 MB memory ceiling is also known to be inflated versus a real device's
~150–180 MB cap.

**Read `Phase P — platform capability spikes` before anything else.** The architecture below is
provisional until real-hardware results come in; at least one section of it (the layer bands) is
directly contingent on a spike outcome.

---

## The problem this structure exists to prevent

`MapRender.TestApp/MainWindow.xaml.cs` is **3053 lines**. It is a good desktop QA tool and it
was right to let it grow that way — it is a scratchpad — but look at what is jammed into that
one class:

| Concern | Members |
|---|---|
| Tile grid + virtualization | `UpdateTiles`, `LoadTile`, `DisplayTile`, `CacheTile` |
| Hillshade | `InitHillshadeDevice`, `ReshadeActiveTiles`, 4 slider handlers |
| Label engine | `RefreshLabels`, `RefreshLabelsCore`, `DrawPointPending`, `CollectCurvedLabel`, `DrawCurvedPending` |
| POI | `PoiToggle_Changed`, `ForcePoiRearbitration`, `EnsurePoiServices`, `ShowPoiPopup`, `HidePoiPopup` |
| Input | mouse down/up/move/wheel, rotate buttons, zoom buttons, `HandleViewportClick` |
| View math | `CurrentCollisionToScreen`, `CenterLonLat`, `RepositionLabelOverlayForPan` |
| Dev harness | `ApplyCommandLineSwitches`, `DumpLabelOverlayIfRequested`, `LogPerf` |

Seven unrelated concerns sharing one field set. Adding POI to it required touching label code,
input code and view-math code, and produced the incumbency bug (`ForcePoiRearbitration`)
precisely because the POI candidate set and the label arbitration state were the same
mutable soup. Adding *navigation* to a structure like that would be worse: navigation needs
the view transform, its own overlay, its own tap behaviour, its own background work and its
own lifecycle.

**The phone app must not repeat this.** Not because the desktop app was built wrong, but
because it is now the fourth or fifth consumer of the same engine and the shape is known.

---

## Layering

Four layers, each allowed to depend only downward.

```
┌──────────────────────────────────────────────────────────────┐
│ MapyCzWpClientRT        WP8.1 WinRT/wpa81 app (host)          │
│   Pages, XAML, platform services, module UI                  │
│   Windows.Web.Http, Windows.Storage, Geolocator, CoreDispatch │
└───────────────────────────┬──────────────────────────────────┘
                            │
┌───────────────────────────▼──────────────────────────────────┐
│ MapyCz.App.Shared (NEW .shproj)   portable app logic          │
│   Module contracts, service interfaces, view state,           │
│   API protocol builders/parsers, module implementations       │
│   NO UI types, NO HTTP, NO IsolatedStorage                    │
└───────────────────────────┬──────────────────────────────────┘
                            │
┌───────────────────────────▼──────────────────────────────────┐
│ MapRender.Shared (EXISTS)         the renderer + wire formats │
│   Br4/ Frpc/ Label/ Poi/ Raster/ Render/ Style/ Platform/     │
└───────────────────────────┬──────────────────────────────────┘
                            │
┌───────────────────────────▼──────────────────────────────────┐
│ BCL (wpa81 sandboxed reference-assembly profile)               │
└──────────────────────────────────────────────────────────────┘
```

**Why a second shared project instead of putting app logic in `MapRender.Shared`.**
`MapRender.Shared` is a renderer library — it is consumed by `Br4Decoder` (a console tool)
and `ParserTest` as well as by the two GUI hosts. Putting a search module or a navigation
route model in there would force those tools to carry app concepts they have no use for, and
would blur the one boundary that has held cleanly all project long. Keep it as the engine.

**Why the app logic is shared at all rather than living in the phone project.** The entire
method of this project has been *prove it on the desktop first, where you can see it and
dump it to a PNG*. `MapRender.TestApp` can import `MapyCz.App.Shared` too, which means a
search module or a route-following algorithm can be exercised in a window on a real keyboard
before it ever runs on a Lumia. That has repeatedly been worth more than it costs.

> **`MapyCz.App.Shared` is optional at Stage 0** — if it feels like ceremony while there is
> only a renderer, put the contracts in `MapyCzWpClientRT/Core/` and extract the shared project
> when the second module lands. What is *not* optional is that the contracts exist and that
> nothing UI-flavoured leaks into them. Extraction is mechanical if that rule holds and
> impossible if it does not.

### Portability constraints (already established, see `RENDERER-PLAN.md` lines 303–313)

A shared project compiles into each target, so the `wpa81` target sets the floor: C#6 language
level, and the **`wpa81` sandboxed reference-assembly profile** for the BCL. No `ValueTuple`, no
`record`, no `System.Numerics`, no `HashSet<T>.RemoveWhere` — and, confirmed the hard way while
building the S6/S7 spike, no `System.Console` (use `System.Diagnostics.Debug.WriteLine`) and no
`RegexOptions.Compiled` (no `Reflection.Emit` in this profile). Verified working: `async`/`await`,
`Task`, LINQ-free generic collections, `Encoding.UTF8.GetString(bytes, 0, len)`.

**Verified today:** both `MapyCzWpClientRT.csproj` and the legacy `HikeMapy.csproj` do a clean
full `Rebuild` with the whole of `MapRender.Shared` — including `Frpc/*` and `Poi/*` — compiled
in, `x86` and `ARM` alike on the RT host. The renderer and the POI stack are portable as they
stand.

---

## The module contract

This is the load-bearing decision. Everything else follows from it.

A **module** is a self-contained map feature that owns some subset of: an overlay layer, tap
behaviour, background data fetching, app-bar entries, and settings. Renderer, POI, hillshade,
navigation, search and place-detail are all modules. The host page knows the *interface*, never
the modules themselves.

```csharp
namespace MapyCz.App.Modules
{
    /// <summary>A self-contained map feature. Registered once at startup; never referenced
    /// by name from the host page or from another module.</summary>
    public interface IMapModule
    {
        /// <summary>Stable identifier. Namespaces this module's settings keys, cache
        /// directory and log lines. Never shown to the user.</summary>
        string Id { get; }

        /// <summary>Called once, in registration order, before the first view update.
        /// Grab services here; do NOT start network work here.</summary>
        void Initialize(IModuleContext context);

        /// <summary>The map moved: pan, zoom, rotation or size. Called on the UI thread,
        /// possibly at frame rate — return fast, defer real work.</summary>
        void OnViewChanged(MapViewState view);

        /// <summary>Tombstoning and resume. The host saves/restores the view itself;
        /// a module saves only its own state.</summary>
        void OnSuspend(IStateWriter state);
        void OnResume(IStateReader state);
    }
}
```

Optional capabilities are **separate interfaces a module opts into**, not methods on the base
that most modules leave empty:

```csharp
/// <summary>Contributes a visual layer to the map.</summary>
public interface IMapOverlay
{
    MapLayerBand Band { get; }        // declared z-band, NOT an integer index
    object CreateLayerVisual();       // host casts to UIElement; keeps this file UI-free
    bool IsVisible { get; set; }
}

/// <summary>Wants a chance at taps. Higher priority sees the tap first.</summary>
public interface IMapTapTarget
{
    int TapPriority { get; }
    bool OnTap(MapTapContext tap);    // true = handled, dispatch stops
}

/// <summary>Contributes buttons/menu items to the app bar.</summary>
public interface IAppBarContributor
{
    IList<AppBarEntry> GetAppBarEntries();
}

/// <summary>Answers free-text queries. The search module aggregates every registered one.</summary>
public interface ISearchProvider
{
    string DisplayName { get; }
    Task<IList<SearchResult>> SearchAsync(string query, MapViewState view, CancellationToken ct);
}
```

**Why capability interfaces and not a fat base class.** Hillshade has no tap behaviour. Search
has no overlay. A fat base means every module carries five empty overrides, and the day
someone needs a sixth capability every module file changes. With opt-in interfaces the host
does `var overlay = module as IMapOverlay; if (overlay != null) ...` and adding a capability
touches only the modules that want it.

### `IModuleContext` — the only thing a module is given

```csharp
public interface IModuleContext
{
    IMapViewTransform View { get; }     // map <-> screen, current zoom/center/rotation
    IHttpService Http { get; }          // GET/POST bytes, no platform types in the signature
    IBlobCache Cache { get; }           // byte[] by key, TTL, namespaced per module
    IImageDecoder Images { get; }       // already exists in MapRender.Shared/Platform
    ILocationService Location { get; }  // GPS, opt-in, refcounted
    ISettings Settings { get; }         // namespaced per module
    IDispatcher Ui { get; }             // marshal to UI thread
    IBackgroundRunner Background { get; }// see the threading rule below
    IPageNavigator Pages { get; }       // push a detail page; NOT the navigation module
    ILog Log { get; }
    IModuleBus Bus { get; }             // module-to-module, see below
}
```

**A module never touches a platform type directly.** No `Windows.Web.Http`, no
`Windows.Storage.ApplicationData`, no `Geolocator`, no `CoreDispatcher`. That is what keeps
modules testable from the desktop host and what stops a `wpa81` API quirk from spreading through
the codebase.

> **Naming trap.** `IPageNavigator` deliberately is *not* called `INavigationService` — the
> "navigation module" (turn-by-turn routing) is coming, and "navigation" is also what WinRT's own
> `Frame.Navigate(typeof(Page))` model is doing under the hood. Two different meanings of the
> word, easy to conflate in code review. Page-switching is `IPageNavigator`; routing is
> `RouteModule` / `IRouteService`.

### Module-to-module communication

Modules must not reference each other. When search needs to drop a pin and place-detail needs
to open from it, they go through a small typed bus:

```csharp
public interface IModuleBus
{
    void Publish<T>(T message);
    void Subscribe<T>(Action<T> handler);
}
```

Messages are plain classes in `MapyCz.App.Messages` (`PlaceSelected`, `RouteRequested`,
`SearchResultsChanged`, `FollowModeChanged`). This is the seam that makes "tap a POI → show
place detail → tap *navigate here* → route module draws a line" work without the POI module
ever knowing that routing exists.

Keep it a dumb dictionary of delegate lists. No reflection scanning, no weak references, no
async dispatch — this is a phone, and messages are few.

---

## Layer bands (z-order)

Overlays declare a **band**, never a number. The host owns the ordering:

```csharp
public enum MapLayerBand
{
    BaseTiles    = 0,   // rendered .br4 tiles           (rotates with the map)
    Terrain      = 1,   // hillshade composite           (rotates with the map)
    MapOverlay   = 2,   // routes, GPX tracks, areas     (rotates with the map)
    CurvedLabels = 3,   // rasterized line-following labels  ─┐
    PointLabels  = 4,   // upright XAML labels                │ upright canvas,
    PoiIcons     = 5,   // POI icons — ABOVE text, see below  │ does NOT rotate
    Markers      = 6,   // search pins, user location         │
    Interaction  = 7,   // popups, chooser sheets            ─┘
    Chrome       = 8,   // buttons, scale bar, attribution
}
```

Two hard rules carried over from the desktop work, both of which cost real time to learn:

1. **Bands 0–2 live on the rotating canvas; 3–8 live on a sibling canvas that never rotates.**
   Rotating tiles individually leaves diamond gaps; rotating labels makes them unreadable.
   Each upright item is positioned by transforming its map point through the same rotation.
   (See `RENDERER-PLAN.md` "Rotation — tile the grid first, then rotate the whole grid".)

2. **Z-order must never ride on the label arbitration sort.** The sort's first key is
   incumbency, so anything that takes its depth from sort position flips depth while panning.
   POI icons paint above text via a *deferred second draw pass* within the band. This is
   `RENDERER-PLAN.md` HANDOFF invariant #3 and it is the kind of thing that looks fine in a
   screenshot and only shows up as flicker in motion.

---

## Tap dispatch

One place, one order, no exceptions.

```
MapPage receives Tap(screenPoint)
  └─ MapInputRouter.Dispatch
       ├─ builds MapTapContext { ScreenPoint, MapPoint, Zoom, SlopPixels }
       ├─ walks IMapTapTarget modules by descending TapPriority
       └─ first module returning true wins; if none, raises MapBackgroundTapped
```

`SlopPixels` comes from `DisplayProperties.LogicalDpi`, targeting ~9 mm (roughly 34px at WVGA,
51px at 720p) — computed, never hardcoded. It is the single number that decides how often the
POI disambiguation chooser appears.

**Invariant (HANDOFF #4): hit targets are stored in MAP space and converted at tap time.**
`PoiHitTarget` as it stands is screen-space, which is fine inside a single frame but wrong to
persist. And do **not** port `CurrentCollisionToScreen` verbatim — the phone rotates the whole
grid rather than keeping an unrotated overlay, so its collision→screen mapping is different.

Suggested priorities (higher = first): `Interaction` popups 100, `Markers`/search pins 60,
`PoiIcons` 50, `MapOverlay` routes 40, base map 0.

---

## Threading rule

**Raw `Task.Run` is banned in modules.** Every background body goes through:

```csharp
public interface IBackgroundRunner
{
    void Run(string what, Action body, Action<Exception> onFailure);
    void RunUi(string what, Action body, Action<Exception> onFailure); // completes on UI thread
}
```

This is HANDOFF invariant #1, promoted from a convention to a type. An exception escaping a
`Task.Run` body becomes an unobserved task exception, is silently discarded, and leaves the
in-flight flag stuck true — a permanently dead layer with **no message anywhere**. It happened
twice on the desktop (`_catalogRequested`, `_fetching`) and it is far harder to diagnose on a
phone with no console. `onFailure` must reset the caller's own state; the runner logs.

Related: catch `Exception` on cache reads, not `IOException`. The original form of that bug
was a too-narrow catch.

---

## Networking and caching — one client, many protocols

The POI stack already demonstrates the right split and it should be generalized rather than
copy-pasted per module:

- **Protocol** (portable, in `MapyCz.App.Shared/Api/` or `MapRender.Shared/Poi/`): builds
  request bytes, parses response bytes. **No HTTP.** `PoiAggProtocol` is the model.
- **Transport** (phone, `MapyCzWpClientRT/Platform/`): one `FrpcClient` doing HTTP + disk cache
  + retry, used by *every* endpoint. `PoiAggSource`'s per-module HttpClient + cache is a
  desktop expedient; do not reproduce it once per module.

Carry these forward, all learned the hard way:

- **`Accept: application/x-frpc` is mandatory on the POST.** Without it the endpoint returns
  an XML error page and the parser dies on "Missing FRPC magic". Set it per-request, not as a
  default header, or icon `GET`s break.
- **Tile-aligned overscan.** Snap the query box *out* to tile boundaries and grow by
  `OverscanTiles`, so the cache key is a function of *which tiles are in view* rather than of
  the exact centre. An earlier version padded around the live centre: it avoided a fetch per
  pan, but every box was unique to its centre, so pan-away-and-back fetched twice. Measured
  after the fix: 6 pans → 1 fetch; a 3000px round trip → `net=2 disk=3`.
- **Cache keys are integers** (`z{zoom}_{tx0}_{ty0}_{tx1}_{ty1}`), not rounded lat/lon.
- **Write-then-rename** for cache writes, so a killed process cannot leave a truncated entry.

`IBlobCache` should namespace by module id and enforce a global size budget with LRU eviction —
`Windows.Storage.ApplicationData` on a 512MB Lumia is not `%TEMP%`.

---

## Folder structure

```
MapyCzWpClientRT/
  App.xaml(.cs)              app lifecycle, service+module registration, ONLY composition
  Core/
    ModuleHost.cs            registry, lifecycle fan-out, overlay assembly
    ServiceRegistry.cs       hand-rolled container (see below)
    MapInputRouter.cs        tap dispatch chain
    ModuleBus.cs
  Platform/                  every wpa81-specific type lives here and NOWHERE else
    PhoneHttpService.cs      Windows.Web.Http, native on this host (S1, PASS)
    BlobCache.cs             Windows.Storage.ApplicationData.Current.LocalFolder + FileIO
                              (S8.2, PASS)
    PhoneSettings.cs         Windows.Storage.ApplicationData.Current.LocalSettings
    PhoneLocationService.cs  Windows.Devices.Geolocation.Geolocator, native
    PhoneDispatcher.cs       CoreDispatcher.RunAsync
    RTImageDecoder.cs        WriteableBitmap.PixelBuffer (IBuffer, via .AsStream()) - NOT an
                              int[], confirmed different shape from the old Silverlight
                              approach (S4, PASS)
    RTFontStore.cs           bare pack-URI form confirmed working: FontFamily("/Assets/Fonts/
                              x.ttf#Family Name") (S3, PASS - see PHONE-SPIKE-RESULTS.md for the
                              debugging trail; the fix that mattered was unrelated to URI syntax)
    PhoneBackgroundRunner.cs Task.Run, confirmed working (S8)
    PageNavigator.cs         Frame.Navigate(typeof(Page)) - WinRT's own navigation model, not a
                              NavigationService URI string
    MemoryBudget.cs          Windows.System.MemoryManager
    DirectXHost.cs           SharpDX via the net45 package build (see S6/S7) - real Device,
                              SwapChainPanel via ISwapChainPanelNative, hosts the production
                              HillshadeRenderer. Confirmed PASS, functional correctness only;
                              real-hardware frame time/memory still unmeasured.
  Map/
    MapView.xaml(.cs)        THE map control: tile grid, pan/zoom/rotate, bands. No module knowledge.
    MapViewTransform.cs      IMapViewTransform implementation
    TileGrid.cs              UpdateTiles/LoadTile/DisplayTile port from TileMapControl
    TileCache.cs
  Modules/
    Renderer/                RendererModule, style loading, label host
    Poi/                     PoiModule, PoiIconStore, chooser sheet
    Hillshade/               HillshadeModule (deferred, see below)
    Search/                  (future)
    Route/                   (future, turn-by-turn)
    Place/                   (future, place detail)
  Pages/
    MapPage.xaml(.cs)        hosts MapView + module UI. TARGET: under 200 lines.
    PlaceDetailPage.xaml(.cs)
    SettingsPage.xaml(.cs)
  Assets/
```

**`ServiceRegistry`, not a DI container.** A `Dictionary<Type, object>` with `Register<T>` /
`Resolve<T>`, ~40 lines. Reflection-based containers cost startup time that matters on this
hardware, and there is no scenario here needing more than singleton registration.

**`MapPage.xaml.cs` has a line budget: 200.** If it exceeds that, something that belongs in a
module has leaked into the host. This is the single most useful check that the structure is
holding, and it is worth writing in a comment at the top of the file.

---

## Phase P — platform capability spikes (DO THIS FIRST)

**Nothing below Stage 0 gets built until this phase is done.** WP8.1 is a dead platform whose
documentation lies by omission, and this project has already been burned by it more than once —
most notably the SharpDX/DirectX saga in S6/S7 below, where "installs" and "compiles clean" both
turned out not to mean "loads at runtime." An API compiling is not evidence it works. Discovering
that at stage 3 means throwing away stage 3.

Build one throwaway page — `SpikePageRT.xaml`, a list of test buttons each writing PASS/FAIL
plus a timing into an on-screen log. Keep it in the repo afterwards as a device smoke test; do
not let it become the app.

> **Emulator results do not count for S4, S5, S6 or S7.** The WP8 emulator reaches D3D feature
> level 11 via WARP and has desktop-class memory and CPU. Real devices are capped at 9_3 with
> ~150–180 MB. A spike that passes only in the emulator has proven nothing about the phone.
> **Confirm a real device can still be deployed to before starting** — VS2015 + a Lumia in
> developer-unlocked state. If no device is available, that fact changes the whole plan and
> should be settled now rather than at stage 5.

Ordered by *risk × how much work it invalidates*, not by convenience.

### S1 — Network: FRPC POST to a 2026 TLS endpoint

**The question.** Can a 2014 TLS stack still complete a handshake with `mapy.com` and
`api.mapy.com`, and does `Windows.Web.Http` support a `POST` of a raw `byte[]` body with a
custom `Accept` header?

**Why first.** If the handshake fails there is no app, and no amount of architecture fixes it.
Modern CDNs have dropped TLS 1.0/1.1 and old cipher suites, and the phone's root-certificate
store was last updated years ago — a chain rooted in a CA that postdates the device simply
will not validate, with no override available to a sandboxed `wpa81` app.

**Confirmed:** this passed in the emulator via native `Windows.Web.Http` (S1, `SpikePageRT.xaml`)
— still needs a real-device confirmation, since the emulator's certificate store and network
stack are not necessarily identical to a real Lumia's.

**Partial evidence already in hand:** `HikeMapy/TileMapControl.xaml.cs:375` fetches
`https://api.mapy.com/v1/maptiles/...` over `Windows.Web.Http` and that app was working. That
de-risks the raster host considerably — but confirm it *still* works today, and note that
`mapy.com/api/poiagg` is a **different host** and may present a different chain.

**Method.** (a) `GetBufferAsync` the known-good tile URL. (b) `POST` a `BuildLookupBox` blob to
`https://mapy.com/api/poiagg` with `Content-Type: application/x-frpc` **and
`Accept: application/x-frpc`**, feed the bytes straight to `PoiAggProtocol.ParseLookupResponse`.
(c) `GET` an icon from `api.mapy.com/poiimg`.

**Pass.** All three return; the FRPC parse yields markers with non-empty titles.

**If it fails.** Distinguish the failure: a TLS/cert failure (no fix in-app — needs a proxy, and
that reshapes everything) from a header/API failure (fixable). `Windows.Web.Http` reports these
as similar-looking `Exception`s, so log `HResult`, not just the message.

### S2 — Text: measurement, wrapping and halo without `FormattedText`

**The question.** How does the label engine measure and draw text on `wpa81` XAML at all?

**Why this is the biggest risk in the list.** The desktop label engine is built on WPF's
`FormattedText` throughout — `MakeFormattedText`, `BuildGeometry` for the vector halo, and the
measurement that feeds the collision quads (`MainWindow.xaml.cs:1906`, `:2002`, `:1960`).
**WinRT XAML on `wpa81` has no `FormattedText` and no `GlyphRun`→`Geometry`**, same gap as the
old Silverlight host had. This is not a porting detail; it is a missing foundation under Phase
6's entire output. It affects the collision pass too, since candidate boxes come from measured
text.

**Method.**
1. Measure: `new TextBlock { Text = ... }` then `Measure(new Size(inf, inf))` and read
   `DesiredSize` — **off the visual tree**. Time 200 measurements. If it needs to be *in* the
   tree to measure, the cost model changes completely and that is the finding.
2. Halo: compare (a) 8 offset `TextBlock` copies, (b) a single `TextBlock` over a blurred
   copy, (c) rasterizing glyphs into the existing `PixelBuffer` and keeping halo work in the
   already-written CPU rasterizer.
3. Cache: confirm a measured-width cache keyed on (text, face, size) is viable, since the
   desktop's real cost turned out to be re-running text shaping, not draw calls
   (`MainWindow.xaml.cs:2520`).

**Pass.** 200 measurements in a frame budget you can live with, and a halo that reads against
both light and dark map background.

**If it fails.** Fall back to rasterizing labels into the tile bitmap via the shared
`PixelBuffer`/`SpriteBlitter` path — slower to build, but it is code this project already owns
and it sidesteps the XAML text stack entirely.

### S3 — Fonts: bundled TTF

**The question.** Does a build-time `Content` TTF load via a pack URI
(`FontFamily="/Assets/Fonts/x.ttf#Family Name"`), and does the map's actual face exist or need
substituting?

**Pass.** The bundled face renders visibly differently from the system default (compare
against a deliberate wrong-font control — "it rendered" is not proof it used *your* font).

**Confirmed PASS in the emulator** — bare `/Assets/Fonts/x.ttf#Family` form, no `ms-appx:///`
scheme needed. Full debugging trail (three URI variants tried, none of which were actually the
problem — the test button had simply never been clicked) in `PHONE-SPIKE-RESULTS.md`. Still
needs a real-device confirmation.

### S4 — Bitmaps: `WriteableBitmap` throughput and pixel format

**The question.** How fast is `int[]` → `WriteableBitmap.Pixels` → `Invalidate()`, and is the
format ARGB or BGRA, premultiplied or straight?

**Why.** Every rendered tile goes through this. A format mismatch shows up as blue-and-orange
swapped output, which is obvious — but *premultiplication* mismatches show up as subtly wrong
edges on antialiased strokes, which is not.

**Method.** Blit a 256×256 `PixelBuffer` 50 times, report ms/blit. Render a known test pattern
with 50% alpha and compare against the desktop's PNG of the same tile.

**Pass.** Colours match the desktop reference; blit cost leaves room for a full grid refresh.

### S5 — Memory: how many tiles fit

**The question.** What is the real app memory cap, and how many live tile bitmaps fit under it?

**Why.** WP8.1 caps apps at roughly 150–180 MB unless the manifest opts into extended memory,
and a 256×256 32-bit bitmap is 256 KB before XAML's own overhead. A full screen plus overscan
plus the label overlay adds up faster than it does on desktop, and exceeding the cap is a hard
kill, not a slowdown.

**Method.** Allocate tile bitmaps in a loop, watching `Windows.System.MemoryManager.
AppMemoryUsage` against `AppMemoryUsageLimit`, until it stops. Report the count.

**Pass.** A number, and a decision on whether `ID_FUNCCAP_EXTEND_MEM` is needed. This number
sets the tile cache budget and the `IBlobCache` LRU ceiling — both currently guesses.

**Run in the emulator so far:** `AppMemoryUsageLimit` reported ~815 MB, which is almost
certainly emulator-inflated (real devices cap at roughly 150–180 MB unless the manifest opts
into extended memory) and should not be used for real budgeting until re-measured on a device.

### S6/S7 — DirectX hillshade, and why the platform fork happened

This is a confirmed PASS on `MapyCzWpClientRT` and settles the platform fork in RT's favor (see
Status at the top). Kept in full detail here since the debugging trail is a reusable lesson for
any future native-library integration on this platform, not just DirectX.

**`Install-Package SharpDX` into `MapyCzWpClient` (Silverlight WP8.1) fails outright** from the
VS2015 GUI: *"You are trying to install this package into a project that targets
'WindowsPhone,Version=v8.1', but the package does not contain any assembly references or
content files that are compatible with that framework."* This corroborates reading the
`.nupkg` folder list directly (`net40`/`net45`/`netstandard1.1`/`uap10.0` only, no Silverlight
WP8.1 folder) with the actual install-time failure. NuGet's compatibility grid's "Windows
Phone" row shows `wpa81` as *compatible* — but `wpa81` is "Windows Phone Store apps 8.1", the
**WinRT** app model sharing Windows 8.1's Store platform (no Silverlight, no
`Microsoft.Phone.dll`, no `System.Windows.*`), a different platform from `MapyCzWpClient`'s
Silverlight flavor despite both being called "Windows Phone 8.1". Legacy Silverlight WP8/8.1
doesn't get its own row in nuget.org's grid any more; `wpa81` only *looks* relevant because it
sits in the same "Windows Phone" line. **S6/S7 are permanently blocked on `MapyCzWpClient`** —
this isn't a version to hunt for, it's a different binary contract, full stop.

**A second host, `MapyCzWpClientRT`, was forked onto the `wpa81` WinRT model to get around this
— and, after three real bugs, it worked. Full account with the exact fixes in
`PHONE-SPIKE-RESULTS.md`'s S6/S7 entry; summary here:**

1. **Wrong SharpDX build.** `uap10.0` installs and compiles cleanly into a `wpa81` project but
   cannot *load* at runtime — it targets UWP/Windows 10 contracts (`System.Runtime`
   **4.0.20.0**), WP8.1 provides only **4.0.10.0**, and WinRT apps have no binding redirects.
   **Installing and compiling proved nothing about loading** — worth remembering generally, since
   NuGet's grid, the installer, and a clean build all agreed and all three check type shapes, not
   runtime assembly identity. Fix: NuGet's grid marks `wpa81` compatible via a *different* asset
   already in the package (`net45`, referencing only classic `mscorlib`/`System`/`System.Core`
   identities WP8.1 genuinely provides) — swap the `<Reference>` `HintPath`s to `lib\net45\`.
2. **Wrong COM interop GUID.** `ISwapChainPanelNative` has a WP8.1-specific IID
   (`F92F19D2-3ADE-45A6-A20C-F6F1EA90554B`, confirmed against the real WP8.1 SDK header,
   `Windows Phone Kits\8.1\Include\windows.ui.xaml.media.dxinterop.h`), **different** from the
   Windows 8.1 desktop / Windows 10 UWP GUID for the same-named interface
   (`63AAD0B8-7C24-40FF-85A8-640D944CC325`) that a general web search or memory would surface
   first. Using the wrong one gave a clean `E_NOINTERFACE`, not a crash — the tell that this was
   an IID problem, not a marshaling problem.
3. **The GUID existed in two places; fixing #2 only updated one.** A `[Guid(...)]` attribute on
   the interface declaration (used by the CLR's implicit QueryInterface on cast) and a separate
   field used for the manual `Marshal.QueryInterface` call need to match. Half-fixing this
   produces a very specific symptom: the manual QueryInterface succeeds (real pointer, hr=0), and
   the very next line — the cast — throws `InvalidCastException`.

What the harness does, now confirmed working rather than aspirational:

- **`DirectXSpike.cs`** creates a real `SharpDX.Direct3D11.Device` (`FeatureLevel.Level_9_3`
  first — see the caveat below about what this check does and doesn't prove), a `SwapChain1` via
  `CreateSwapChainForComposition`, and wires it to a XAML `SwapChainPanel` through the
  WP8.1-specific `ISwapChainPanelNative` above.
- **It hosts the actual production `HillshadeRenderer`** from `MapRender.D3D` — not a toy
  triangle. Confirmed: the real `Hillshade.hlsl` compiles at `vs/ps_4_0_level_9_3` via
  `SharpDX.D3DCompiler` at runtime and draws a visibly-shaded, visibly-animating pyramid
  (screenshot-verified — the first synthetic tile was uniform elevation, which produces a zero
  Sobel gradient and therefore a frame that never visibly changes regardless of `SunDirection`;
  fixed by generating a small pyramid instead, which is what actually proved the per-frame
  constant-buffer update path works, not just the one-time draw).
- **S6 (compositing) confirmed by construction, not inferred:** `SpikePageRT.xaml` puts a
  `TextBlock` in the *same* `Grid` cell as the `SwapChainPanel`, after it in markup order —
  ordinary XAML z-order. Screenshot confirms the full sentence stayed legible over the live,
  animating D3D content.
- **Caveat on the feature-level check:** `Attach()` explicitly requests
  `{FeatureLevel.Level_9_3, FeatureLevel.Level_9_1}`, so it will read back `Level_9_3` on *any*
  driver satisfying at least that level — WARP (the emulator) included, since the array never
  gives it room to report higher. **Reading `Level_9_3` is not evidence this ran on real hardware
  rather than the emulator** — an earlier version of the harness's own log text claimed otherwise
  and was wrong; corrected in `DirectXSpike.cs`. Frame time, GPU driver behavior, and memory
  headroom are still real-hardware-only unknowns.
- **`DirectXSpikeLauncher` is the load-bearing lesson, independent of the final PASS.** Every
  SharpDX touch sits behind a `NoInlining` call whose signature takes/returns `object`. Without
  that, an assembly-load failure happens while JITting the *click handler*, before its own
  `try/catch` is entered — which is why the first (failing) attempts killed the app with no log
  output whatsoever and looked like an inexplicable crash rather than a clean answer. **Structure
  any future optional-native-library spike this way from the start.**

**Two build-only obstacles hit and fixed along the way** — worth knowing if this is ever redone:
1. SharpDX's `uap10.0` packages each ship a sibling `.pri` (Package Resource Index) next to
   their `.dll`; MSBuild auto-copies it, and the packaging step's PRI merge rejects it as
   invalid (`error 0xdef00101: MakePRI: PRI file is invalid`) — they're empty placeholders,
   these libraries have no real resources. Fix: delete the `.pri` files from the vendored
   `packages/SharpDX.*.4.2.0/lib/uap10.0/` folders; nothing legitimately needs them.
2. `STRIPPRIVATESYMBOLS` (the Store-submission `.appxsym` step) fails on SharpDX's bundled
   `.pdb` format (`EC_FORMAT`). Irrelevant for local sideload/debug — disabled via
   `<AppxSymbolPackageEnabled>false</AppxSymbolPackageEnabled>`.

**A cross-cutting portability gap this surfaced, fixed in `MapRender.Shared` itself (applies to
any future WinRT/wpa81 host, not just the spike):** the `wpa81` reference-assembly profile has
neither `System.Console` (all the `Br4/*Decoder.cs` verbose-trace `Console.WriteLine` calls,
switched to `System.Diagnostics.Debug.WriteLine`, with `Br4Decoder.exe` given a
`ConsoleTraceListener` so its CLI `debugblock` output stays visible) nor `RegexOptions.Compiled`
(no `Reflection.Emit` in this sandboxed profile — two `Regex` constructions in `Style/*.cs`
had the flag dropped). Both were silent-until-now because neither Silverlight nor desktop ever
exercised this reference-assembly floor.

### S8 — Cheap confidence checks

Fast, and each one would be annoying to discover mid-implementation:

- **Shared project import** — `MapyCzWpClientRT` imports both `MapRender.Shared.projitems` and
  `MapRender.D3D.projitems` and builds clean, `x86` and `ARM` alike. Uncovered the
  `Console`/`RegexOptions.Compiled` gap noted in S6/S7 above — worth remembering this check
  exists even though it now shows PASS.
- **`RotateTransform` on a Canvas of ~30 `Image` children** — smooth, or does it re-rasterize?
- **`ApplicationData.LocalFolder`** write/read/delete throughput for a 50 KB blob.
- **`Geolocator`** returns a fix, and the capability is declared correctly.
- **Manipulation events** — pinch-zoom and drag deltas behave as the pan/zoom model expects.

### Output of Phase P

A short **`PHONE-SPIKE-RESULTS.md`**: one line per spike, PASS/FAIL, the measured number, and
for every FAIL the chosen fallback. Then revise the staging table below against it — the
spikes exist to change the plan, not to rubber-stamp it.

---

## Staging

Build the seams at Stage 0, with only the renderer behind them. Do not build all six module
folders up front.

| Stage | Content | Done when |
|---|---|---|
| **0** | `ServiceRegistry`, `IMapModule`, `IModuleContext`, `ModuleHost`, `MapInputRouter`, band enum on `MapyCzWpClientRT`. Platform services: http, cache, settings, dispatcher, image decoder, background runner. `MapPage` hosting an empty `MapView`. (`MapRender.Shared.projitems` and `MapRender.D3D.projitems` are already imported and build clean.) | App deploys, shows blank map, no modules registered, nothing crashes |
| **1** | `RendererModule` — tile grid + `.br4` render + pan/zoom. Port `TileMapControl.xaml.cs:265-410` (`UpdateTiles`/`LoadTile`) with the tile source swapped from raster fetch to `TileRenderer.Render`. | Real map content over the known-dense z16 area; pan into empty area = background only, no crash |
| **2** | Rotation: rotating canvas for bands 0–2, upright sibling for 3–8. | Rotate 45°, no diamond gaps, chrome stays upright |
| **3** | Labels — point labels then curved. **Built and working, but too slow — see `PHONE-TEXT-RASTER-PLAN.md`**, a subplan replacing the XAML-`TextBlock`-per-glyph approach with real glyph rasterization into one bitmap surface. The bundled-font mechanism (build-time `Content` + bare pack URI) is confirmed PASS in the emulator (S3); confirm again on real hardware before relying on it here. | Labels legible at real density; measure frame time before adding more |
| **4** | `PoiModule` — `/poiagg` via the shared `FrpcClient`, icons, same-mark spiral, tap chooser. Phase 7b in `RENDERER-PLAN.md` has the detail. | Both members of each known co-located pair reachable by tap |
| **5** | `HillshadeModule` — SharpDX via `net45` is confirmed functionally working (S6/S7 PASS, see above): real shader, real device, real XAML compositing. **Still needs a real-hardware run** before frame time/memory are known. Self-contained work regardless; keep it out of stages 1–4. | Shaded relief on device at an acceptable frame time |
| **6+** | Search, place detail, routing — each a new folder under `Modules/`, each touching **zero** existing *module* files. | Adding one changes `MapPage` only by *registration*, not by *restructuring* — see below |

### What "no edits to the map page" does and does not mean

An earlier draft of this document claimed adding a module should require **zero** edits to
`MapPage.xaml`. That is wrong, and pretending otherwise would produce worse code than admitting
it: a search box, a bottom sheet and a result list are XAML, and they have to live somewhere in
the tree.

The workable rule is about *what kind* of edit:

- **Each module ships its own `UserControl`** in its own folder — `Modules/Search/SearchBar.xaml`,
  `Modules/Place/PlaceSheet.xaml`. The module owns that markup outright.
- **`MapPage.xaml` provides a small number of named, empty slots** — a `Grid`/`Canvas` per band
  plus `TopBarHost`, `BottomSheetHost`, `OverlayHost`. Modules are inserted into them by
  `ModuleHost` at runtime, not written into the page's markup.
- **The acceptable edit** is adding a module to the registration list in `App.xaml.cs`, and
  occasionally adding a *new slot* when a genuinely new kind of UI position appears.
- **The unacceptable edit** is `MapPage.xaml.cs` growing knowledge of what the module does:
  fields holding its state, event handlers for its buttons, `if (searchIsOpen)` branches. That
  is the exact mechanism by which `MainWindow.xaml.cs` reached 3053 lines, and it is what the
  200-line budget is really guarding against.

So the honest acceptance criterion for stage 6 is: **adding search touches `App.xaml.cs`
(one line), `Modules/Search/*` (new files), and nothing else with logic in it.**

### The app bar — no exception needed on this host

WP8.1 Silverlight's `ApplicationBar` was not a `UIElement` and did not live in the visual tree,
which forced `IAppBarContributor` to be built entirely in code. **WinRT's `AppBar`/`CommandBar`
on `wpa81` is a real `FrameworkElement`** — assigned to `Page.BottomAppBar` (or `TopAppBar`),
holding real `AppBarButton`/`AppBarToggleButton` children, fully expressible in XAML. That
removes the one case in the Silverlight-era design that needed a hand-written adapter.

`IAppBarContributor` can follow the same named-slot pattern as every other module: `ModuleHost`
owns an empty `CommandBar` assigned to `MapPage.BottomAppBar`, and each contributor adds its
`AppBarButton`s (built from its own `AppBarEntry` descriptors, still a plain data class — no
UI-flavoured leak into `IModuleContext`) into that `CommandBar`'s `PrimaryCommands`/
`SecondaryCommands` collections at `Initialize` time. `AppBarButton.Icon` takes a `Symbol` or a
`BitmapIcon`, not the old 76×76 white-on-transparent PNG convention — check `MapPage`'s 200-line
budget still holds once this is wired up at stage 0, since it's now genuinely just composition
rather than a bespoke code path.

---

## Rules that keep it from rotting

1. **Modules never reference other modules.** Bus messages or shared services only.
2. **Platform types live only under `Platform/`.** If `Windows.` (or any WinRT namespace)
   appears anywhere else, that code is not testable and not portable.
3. **`MapPage` composes; it does not implement.** 200-line budget. Modules bring their own
   `UserControl`s into named slots; the page never holds module state or module event handlers.
4. **No raw `Task.Run` in modules.** `IBackgroundRunner` only.
5. **Overlays declare a band, never a z-index.**
6. **Hit targets in map space, converted at tap time.**
7. **Clear the arbitration incumbency state whenever the candidate set changes** — not just
   the "has previous" flag. This is `ForcePoiRearbitration`, HANDOFF invariant #2, and it is
   the bug that made 12 of 18 POI icons silently vanish.
8. **Every new module gets a folder under `Modules/` on day one**, even if it starts as one
   file. Files that start at the host's root never move out of it.

---

## Deliberately not doing

- **No MVVM framework.** MVVM Light / Prism / Caliburn all cost startup time and indirection
  for an app whose main screen is a custom-drawn canvas, not a form. Plain code-behind on the
  map page, small hand-written view models on the detail/settings pages.
- **No reflection-based DI**, per above.
- **No module auto-discovery by assembly scanning.** Registration is an explicit list in
  `App.xaml.cs` — it is one line per module, it is greppable, and it makes startup order
  visible rather than emergent.
- **No `async void`** except event handlers, where the framework requires it.
- **No shared mutable state between modules.** If two modules need the same data, it belongs
  in a service behind an interface.

---

## Open questions, to settle when the relevant stage starts

- **Does the bundled-font mechanism hold up on real hardware**, not just the emulator (build-time
  `Content` + bare pack URI — confirmed PASS in the emulator, see S3)? Checkable in an afternoon
  once a device is available; not expected to be a real risk given the emulator result, but not
  yet proven.
- **Label density performance on real Lumia hardware.** Per-glyph `TextBlock` count may not
  scale. Not discoverable from the desktop; measure at stage 3 before building on top of it.
- **`MapyCz.App.Shared` as a real `.shproj`, or a folder until module #2?** See the note in
  Layering. Decide at stage 4, when POI becomes the second module and the question stops
  being hypothetical.
- **Tombstoning granularity** — whether modules serialize state individually or the host
  snapshots one blob. Cheaper to decide once a module has non-trivial state.
