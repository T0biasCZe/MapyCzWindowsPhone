# Plan: map search (suggest-as-you-type + full search)

## Context

`Map/MapView.xaml` already has the top-bar search field the old Android/iOS app used
(rounded white field, magnifying-glass glyph) - but it's a stub: `SearchBar_Tapped` does
nothing (`// TODO: wire once a search page exists`). This plan wires it up for real.

Two endpoints, reverse-engineered from real captures this session:

- **Suggest** (as-you-type autocomplete): `GET https://mapy.com/api/suggest/?count=8&phrase=...
  &lon=...&lat=...&zoom=...&enableCategories=1&lang=cs%2Csk%2Cen&personalize=1
  &includeNonEntityTypes=1&userLat=...&userLon=...&userAccuracy=...` - plain JSON, no FRPC.
- **Full search** (Enter/submit): `POST https://mapy.com/api/search` - FRPC, same binary
  protocol `PoiAggProtocol`/`PoiDetailProtocol` already use elsewhere in this app.

Both were captured for real queries ("hadex poruba", "mcdonalds") and are saved/decoded in
`br4-research/searchdata/` (`mcd-request.txt` / `mcd-response.txt` - the full-search pair;
`Br4Decoder.exe frpcdump <file>` decodes either one, mojibake/CRLF corruption repair included).

**Key finding that shapes this whole plan**: full-search result items are shaped exactly like
the POI markers this app already knows how to open - `id`, `source`, `title`, `mark.lat/lon`,
`bbox`, `category`, `poiTypeId`, `icon`, `secondRow` (address/category line), `relevance`,
`popularity`. That is precisely the `PoiId`/`Title`/`Source`/`Lat`/`Lon` shape
`OpenPlaceRequested` already carries into `PlacePage`. **No new detail page is needed** - a
tapped search result reuses the exact navigation path a tapped map POI already uses.

## Full search request/response shape (from the decoded capture)

Request - FRPC `Call`, method `complexSearch`, two args:
```
arg[0]: (String) "<query text>"
arg[1]: (Struct)
  allowCorr:      bool   true
  autoCorr:       bool   true
  personalize:    int    1
  zoom:           int    <current map zoom, rounded>
  fromLongitude:  double \ current viewport bounding box
  toLongitude:    double |  (min/max lon, min/max lat - NOT center+radius)
  fromLatitude:   double |
  toLatitude:     double /
  limit:          int    200   (capture value - plenty; UI will only show the first N)
  lang:           array  ["cs","sk","en"]
```

Response - FRPC `Response`, top-level struct with (relevant fields only):
```
status, statusMessage, resultCount, totalCount
result: array of:
  id: long,  source: string,  title: string,  firstRow: string,  secondRow: string
  category: string,  poiTypeId: long,  resultType: string ("poi" seen; others exist)
  mark: { lat: double, lon: double }
  bbox: { leftLat, leftLon, rightLat, rightLon }
  icon: { "1": url, "2": url, "3": url }   -- three sizes, same shape as PoiMarker's icon field
  relevance: double, popularity: double, reviewPercentage: long (optional)
```

This maps 1:1 onto a new `SearchResultItem` mirroring `PoiMarker`'s own shape (see
`MapRender.Shared/Poi/PoiMarker.cs` for the precedent, if it exists, or `PoiLookupResult`'s
parsing pattern in `PoiAggProtocol.ParseLookupResponse`).

## Suggest request/response shape (VERIFIED against two live captures)

Plain REST GET, JSON body - hit directly from a dev machine (mapy.com is plain public HTTPS,
unlike vectmap.mapy.cz) and saved to `br4-research/searchdata/suggest-opav-sample.json` and
`suggest-mcdonalds-sample.json`. This superseded an earlier paraphrased guess (`name`/`title`/
`position` at the item's own level) that shipped and produced blank suggestion rows on-device -
the real shape nests almost everything under `userData`:
```
result: [
  {
    category: "premise" | "municipality_cz" | "street_cz" | "query" | ...,
    userData: {
      suggestFirstRow:  "McDonald's",              // main line
      suggestSecondRow: "Restaurace ..., Opava",    // subtitle
      latitude, longitude: double,                  // 0/0 for a "query" (often-searched-text) hit - not a real place
      id: long, source: "firm" | "base" | "muni" | "stre" | "query" | ...,
      resultType: "poi" | "query_top",
      ... (badge, bbox, popularity, relevance, ...)
    }
  },
  ...
]
```
`SuggestItem.HasPlaceId` is deliberately narrower than "id+source present" (every category has
those, including "query" hits, whose id/source identify the *saved query*, not a place) - it's
only set for `category=="premise"` with `source` "firm"/"base", matching what `PlacePage`'s
detail fetch actually expects. See `Modules/Search/SuggestClient.cs`'s own doc comments.

## Design

### 1. `MapRender.Shared/Search/SearchProtocol.cs` (new, portable, no HTTP)

Mirrors `PoiAggProtocol.cs`'s split (build request bytes / parse response bytes, no HTTP
stack of its own):
- `BuildComplexSearch(string phrase, BoundingBox viewport, int zoom, SearchOptions options)`
  -> `byte[]` via `FrpcWriter.BuildCall("complexSearch", ...)`, same struct shape as above.
  `BoundingBox` already exists (used by `PoiAggProtocol`) - reuse it for the four corner
  doubles.
- `ParseSearchResponse(byte[] data)` -> `SearchResult { Status, ResultCount, TotalCount,
  List<SearchResultItem> Items }`, same `FrpcReader.Decode` + struct-walk pattern as
  `PoiAggProtocol.ParseLookupResponse`.
- `SearchResultItem { Id, Source, Title, SecondRow, Category, PoiTypeId, Lat, Lon }` - only
  the fields the UI/navigation actually needs, same "grow it alongside the UI" discipline
  `PlaceNavigationArgs` itself follows.

### 2. `MapyCzWpClientRT/Modules/Search/SuggestClient.cs` and `SearchClient.cs` (new)

Two small static classes, same shape as `PoiReviewsClient`/`PoiPhotosClient`:
- `SuggestClient.FetchSuggestions(string phrase, double lon, double lat, int zoom, double
  userLat, double userLon, double userAccuracy)` - builds the URL, `MapyHttpClient.GetBytes`,
  `JsonObject.TryParse`, walks `result[]` into a `List<SuggestItem>`. Empty list on any
  failure/no-network, same graceful-miss contract as every other client in this app.
- `SearchClient.Search(string phrase, BoundingBox viewport, int zoom)` - calls
  `SearchProtocol.BuildComplexSearch`, `MapyHttpClient.PostFrpc` (already used by
  `PoiDetailProtocol`'s caller - same endpoint family, `application/x-frpc`), then
  `SearchProtocol.ParseSearchResponse`. Returns `null`/empty result on failure.

Both run their HTTP off the UI thread (`Task.Run`, matching `RefreshCacheStatsAsync`'s own
pattern) - `MapyHttpClient` is a blocking WinRT-task wrapper, never called directly from a UI
event handler.

### 3. UI: a real search box + suggestion dropdown + results list, replacing the stub

> **SUPERSEDED - see `PHONE-SEARCH-UI-PLAN.md`.** The sketch below was written before the UI
> was actually designed; the real design (pins + a bottom results drawer + a selected-place
> card, as a five-state machine) lives in that companion document. What stays true here: the
> debounce, the `MenuOverlay` scrim/z-order convention, and reusing `OpenPlaceRequested` rather
> than building a new detail page.

The existing `Border`/`TextBlock` placeholder in `MapView.xaml`'s `TopBar` becomes a real
`TextBox` (`InputScope="Search"` or plain text, `KeyDown` handling Enter). Two new overlay
panels living in `RootGrid`, same z-order/scrim convention as `MenuOverlay`:

- **Suggestion dropdown** - a `ListBox`/`ItemsControl` anchored right under the search box,
  visible only while the box has focus and has 1+ characters. A `DispatcherTimer` debounces
  keystrokes (~300 ms idle, same shape as `MapView`'s own view-state-save timer) before
  calling `SuggestClient.FetchSuggestions` - a suggest call per keystroke would be wasteful
  and load-bearing on the user's chosen proxy. Tapping a suggestion either:
  - if it carries a `position` (an address/POI with known coordinates): center the map there
    (reuse `CenterOnGpsRequested`'s message shape, or a new `CenterOnRequested{Lat,Lon,Zoom}`
    if a zoom needs to travel with it) and, if it also carries `id`/`source`, publish
    `OpenPlaceRequested` straight away - matching how mapy.cz's own suggest dropdown works
    (nnpicking a POI suggestion jumps straight to its page);
  - otherwise treats it as query text and re-runs full search (see below).
- **Results list** - shown after Enter/full-search returns: a full-width panel (could reuse
  `MenuOverlay`'s "scrim + panel from the top" shape, or a simpler `ListBox` docked under the
  top bar) listing `title` / `secondRow` per `SearchResultItem`, most-relevant first (the
  response is presumably pre-sorted by `relevance` - confirm, don't re-sort blind). Tapping a
  row publishes `OpenPlaceRequested{PoiId=Id, Title=Title, Source=Source, Lat=Lat, Lon=Lon}` -
  the existing POI-tap path, unchanged. A "no results" state and a loading spinner (reuse
  `SpinnerModule`'s existing chrome spinner, or a small inline one) cover the two non-happy
  paths.

`SearchBar_Tapped`/`KeyDown` live in `MapView.xaml.cs` (the search box is chrome, same file
that already owns `HamburgerButton_Click`/`MenuScrim_Tapped`) - no module involvement needed
for the box itself, only for turning a chosen result into `OpenPlaceRequested`, which already
exists.

### 4. Wiring the search's bounding box + zoom

`SearchClient.Search`/`SuggestClient.FetchSuggestions` need the current viewport (bbox for
full search's `from/to Longitude/Latitude`, lon/lat/zoom for suggest's query params).
`MapView` already exposes `MapViewTransform.GetCenterLatLon` - extend it (or add a sibling
`GetViewportBounds(out BoundingBox box)`) the same way `GetCenterLatLon` was added for
view-state persistence, projecting the four viewport corners through the existing
`FromGlobalPixels`-style inverse Mercator math `PoiAggProtocol` already has. `MapView` passes
this + `_transform`'s current zoom into the search flow - it already owns both.

### 5. Files touched

- **New:** `MapRender.Shared/Search/SearchProtocol.cs`, `Modules/Search/SuggestClient.cs`,
  `Modules/Search/SearchClient.cs`, `Modules/Search/SuggestItem.cs` (plain data class).
- **Modified:** `Map/MapView.xaml` (real search `TextBox` + suggestion dropdown + resultse
  panel), `Map/MapView.xaml.cs` (wire `TextChanged`/`KeyDown`, debounce timer, dropdown/results
  visibility, `OpenPlaceRequested`/center-map publishing), `Map/MapViewTransform.cs` (viewport
  bounds helper), `Core/Messages.cs` (only if suggest needs a new "center + open" message -
  may reuse existing ones), `MapyCzWpClientRT.csproj` / `MapRender.Shared.projitems` (new
  files).
- **Not touched:** `PlacePage`/`PlaceNavigationArgs`/`OpenPlaceRequested` - reused as-is.

## Verification

1. Build clean.
2. Type a query - suggestions appear after the debounce, sourced from a real device request
   (confirm via the same `[MapyHttp]`-style log line convention already in `MapyHttpClient`).
3. Tap a suggestion with a position - map recenters; if it carries an id/source, `PlacePage`
   opens directly, same as tapping a POI icon.
4. Type a query and press Enter - results list appears, populated from the real
   `/api/search` FRPC response; tap a result - `PlacePage` opens with the right title/coords.
5. Empty/garbage query - suggest returns few/no items, full search shows a "no results" state,
   neither crashes.
6. No network / proxy misconfigured - both degrade to empty results, no crash, matching every
   other client's graceful-miss contract in this app.
7. ~~Confirm the suggest JSON field names~~ - done; see "Suggest request/response shape" above.
