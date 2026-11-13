# Plan: search UI (pins + results drawer + selected-place card)

Companion to **PHONE-SEARCH-PLAN.md**, which covers the two endpoints and the client classes
(`SearchProtocol` / `SearchClient.SearchFinal` / `SuggestClient.SearchSuggest` - all already
built and building clean). This document covers only what happens on screen once those return
a list.

## What already exists (so this plan doesn't re-derive it)

- **Search box**: `Map/MapView.xaml` `TopBar` - a white `Border` with a hand-drawn magnifier
  glyph and a placeholder `TextBlock`. `SearchBar_Tapped` is a stub.
- **Map-space pins**: `Modules/Poi/PoiModule.cs` is a complete worked example - icons in a
  band `Canvas`, positions stored in MAP space and re-projected every frame via
  `MapProjection.MapToScreen`, taps answered geometrically through `IMapTapTarget` +
  `PoiHitTester` rather than per-element XAML hit-testing.
- **Chrome overlays**: `MenuOverlay` in `MapView.xaml` is the precedent for "full-screen scrim +
  a positioned panel on top, last in document order = topmost".
- **Place page**: `OpenPlaceRequested{PoiId,Title,Source,Lat,Lon}` -> `MapView`'s subscription ->
  `PlacePage`. Search results carry exactly those five fields (see PHONE-SEARCH-PLAN.md).
- **Back button**: `IBackPressOverride` (implemented by `PlaceGalleryPage`) gets first refusal
  before `App` does `Frame.GoBack()`. `MapPage` does **not** implement it yet.
- **Tap priority table** (`Core/IMapTapTarget.cs`) already reserves **60 = "Markers/search
  pins"**, above `PoiModule`'s 50 - so a search pin tap correctly beats a POI icon underneath it.

## The five states

```
 [1] Idle ──type──> [2] Suggesting ──Enter/submit──> [3] Results ──tap pin/row──> [4] Selected
      ^                   │                               ^                            │
      │                   └────tap a place suggestion─────┼────────────────────────────┘
      │                                                   │        (skips the drawer)
      │                                             cancel│                            │
      └───────────clear / back────────────────────────────┴──────────"Detail"──────> [5] PlacePage
```

| # | State | Map | Bottom of screen | Top bar |
|---|-------|-----|------------------|---------|
| 1 | **Idle** | normal | nothing | placeholder text |
| 2 | **Suggesting** | normal (dimmed by scrim) | nothing | live `TextBox` + dropdown under it |
| 3 | **Results** | pin per result | **drawer** - scrollable result list | query text + ✕ clear |
| 4 | **Selected** | only the selected pin | **card** - one place + 2 buttons | query text + ✕ clear |
| 5 | **PlacePage** | (separate page) | | |

**Transitions**

- 1 -> 2: tapping the search box focuses it; typing drives the debounced suggest call.
- 2 -> 3: Enter/submit runs `SearchClient.SearchFinal` -> pins + drawer.
- 2 -> 4 **directly**: tapping a suggestion that carries a place (`HasPlaceId`/`HasPosition`) -
  per the explicit request, this **skips the drawer**: one pin, card shown.
- 3 -> 4: tapping a pin on the map, or a row in the drawer.
- 4 -> 3: the card's **cancel** button, or back.
- 4 -> 5: the card's **detail** button -> publishes the existing `OpenPlaceRequested`.
- any -> 1: the ✕ in the search box, or back from state 3.

**The one edge case the sketch doesn't cover**: state 4 reached *directly from a suggestion*
has no drawer to go back to. Recommendation: cancel/back from a suggestion-originated selection
returns to **Idle (1)**, not to an empty drawer - the card remembers which state it came from
(a single `_cameFromDrawer` bool). Alternative (run the full search in the background on a
suggestion tap so a drawer always exists) costs a second network round trip for something the
user didn't ask for - not worth it.

## Components

### A. `Modules/Search/SearchPinsModule.cs` (new module)

`IMapModule` + `IMapOverlay` + `IMapTapTarget`. Band `Markers` (6), `TapPriority => 60`.
Structurally a stripped-down `PoiModule`:

- Holds `List<SearchResultItem>` + a selected index (-1 = none).
- Positions in MAP space (`MapProjection.LatLonToMapPixels`), re-projected every
  `OnViewChanged` through `MapProjection.MapToScreen` - **never** cache screen coordinates
  (HANDOFF invariant #4; `PoiModule.RepositionActiveIcons` is the pattern to copy).
- Pin visual: a numbered teardrop/circle drawn from primitives (`Ellipse` + `TextBlock` with the
  1-based rank), matching how every other chrome glyph in this app is drawn rather than
  depending on an icon font. Numbering ties a pin to its drawer row visually, which is what
  mapy.cz itself does. The selected pin renders larger / in the accent red
  (`#FFE81123`, the same accent `PlacePage`'s header uses).
- In state 4 only the selected pin is added to the canvas - per the request ("display just the
  one pin").
- `TryHandleTap` -> `PoiHitTester.HitTest` over the current pins -> publishes
  `SearchSelectionChanged{Index}`. It does **not** navigate; the panel owns state.

Driven purely by bus messages, so it never references the panel.

### B. `Controls/SearchPanel.xaml(.cs)` (new UserControl) - dropdown + drawer + card

All three bottom/overlay surfaces in **one** control with three mutually exclusive root
`Grid`s, because they share the query text, the result list and the state machine. Keeping it
out of `MapView.xaml.cs` matters: that file is already 526 lines and owns pan/zoom/navigation.

`MapView` hosts it as the last child of `RootGrid` (topmost, same z-order convention as
`MenuOverlay`) and calls `SearchPanel.Initialize(bus, background, ui, view)` from its own
`Initialize`, where all four are already in hand.

**B1. Suggestion dropdown** (state 2) - anchored directly under `TopBar`, full width, over a
full-screen scrim (tap scrim = dismiss, exactly like `MenuScrim_Tapped`). An `ItemsControl` in
a `ScrollViewer`; each row is one line of `SuggestItem.Text` + a smaller grey `Subtitle`.
Keystrokes are debounced ~300 ms by a `DispatcherTimer` before calling
`SuggestClient.SearchSuggest` - the same debounce shape `MapView`'s view-state save timer uses.
A suggest call per keystroke would hammer the user's own proxy for nothing.

**B2. Results drawer** (state 3) - bottom ~50% of the screen, opaque dark panel
(`#EE000000`, consistent with `MenuOverlay`'s `#CC000000`), `ListBox`/`ItemsControl` inside a
`ScrollViewer`. Row layout, per the request:

```
┌───────────────────────────────────────────────────────┐
│ ┌────┐  McDonald's                            11,5 km │
│ │icon│  Restaurace, U Fortny 49/10, Opava             │
│ └────┘                                                │
├───────────────────────────────────────────────────────┤
│ ┌────┐  McDonald's                            12,7 km │
│ │icon│  Restaurace, Francouzská 5, Ostrava-Poruba     │
│ └────┘                                                │
└───────────────────────────────────────────────────────┘
```

- 3-column `Grid` per row: icon `48x48` (`Auto`) | title + `secondRow` (`*`) | distance (`Auto`).
- Title 18px white; `SecondRow` 14px grey, `TextTrimming` (never wraps to a third line -
  addresses are long and rows must stay uniform height, ~72 DIP, or the list scrolls badly).
- Row height fixed so ~5 rows are visible on a 480x800 screen.
- Tapping a row -> `SearchSelectionChanged{Index}` -> state 4.

**B3. Selected-place card** (state 4) - replaces the drawer, ~140 DIP tall, same dark panel:

```
┌───────────────────────────────────────────────────────┐
│ ┌────┐  McDonald's                            11,5 km │
│ │icon│  Restaurace, U Fortny 49/10, Opava             │
│ └────┘                                                │
│            [  Zpět  ]        [  Detail  ]             │
└───────────────────────────────────────────────────────┘
```

Same three-column header row as a drawer row (deliberately - identical control template, so
the selected row visually "lifts" out of the list), plus two buttons:
- **Zpět** (cancel) -> back to the drawer (state 3), or Idle if there is no drawer (see the
  edge case above).
- **Detail** -> publishes `OpenPlaceRequested{PoiId=Id, Title=Title, Source=Source, Lat=Lat,
  Lon=Lon}`, which `MapView` already turns into a `PlacePage` navigation. **No new page, no
  new navigation code.**

> ⚠️ `MapView.NavigateOnFreshDispatcherTurn` already exists precisely because calling
> `Frame.Navigate` synchronously inside a tap handler crashes natively on this platform
> (0xC0000005). The `OpenPlaceRequested` path goes through it, so publishing the message from a
> button handler is safe - do **not** shortcut around it.

### C. `Map/MapView.xaml(.cs)` changes

1. Replace the placeholder `TextBlock` in `TopBar` with a real `TextBox` (transparent
   background, no border - the white `Border` around it stays), plus a ✕ clear button that
   appears once there's text. Keep the magnifier glyph.
2. Host `<controls:SearchPanel x:Name="SearchPanel"/>` as the last `RootGrid` child.
3. `ChromeVisible=false` (StopMapPage's reduced-chrome mode) must also hide/reset the panel -
   the existing property already force-closes `MenuOverlay`, add the same for search.
4. Subscribe the new center/fit messages (§D) - `MapView` owns the only mutable
   `MapViewTransform`, so it must be the one to act, same ask-don't-do shape as
   `CenterOnGpsRequested`.
5. `TryHandleBackPress()` - unwinds 4 -> 3 -> 1, returns false when idle. (Bonus: it can close
   `MenuOverlay` too, which today the back button ignores.)

### D. `Core/Messages.cs` additions

| Message | Published by | Consumed by |
|---------|--------------|-------------|
| `SearchResultsChanged { List<SearchResultItem> Results }` | SearchPanel | SearchPinsModule |
| `SearchSelectionChanged { int Index }` (-1 = none) | either | the other |
| `SearchCleared` | SearchPanel | SearchPinsModule |
| `CenterMapRequested { double Lat, Lon; int Zoom; double ScreenOffsetY }` | SearchPanel | MapView |

`CenterMapRequested` rather than reusing `CenterOnGpsRequested`, because a zoom level needs to
travel with it (that message deliberately preserves the user's zoom - see its doc comment).
`ScreenOffsetY` handles a real problem: with a half-screen drawer open, "centered" means
centered in the **visible upper half**, so selecting a pin shouldn't hide it behind the drawer.

### E. `Pages/MapPage.xaml.cs`

Implement `IBackPressOverride`, delegating to `MapView.TryHandleBackPress()`. Also register
`SearchPinsModule` in the existing module array.

## Data details worth getting right

### Distance - compute it locally, don't trust the field blindly

Each result carries `simplifiedDistance`. **Verified against the real capture**: it is
kilometres **from the search viewport centre**, not from the user. Item[0] (Opava McDonald's,
49.9411/17.8997) against the request's own bbox centre (49.8778/18.0272) works out to 11.54 km
by flat approximation; the response says `11.5259`. Item[1] likewise: computed 12.74 vs
response `12.7242`. Two independent matches to ~0.1% - the interpretation is settled.

That is *not* what a user reading "distance" expects. So:
- **GPS fix available** (`GpsFixChanged`, already published by `GpsMarkerModule` and already
  cached by `GpsButtonModule` - same subscription): compute great-circle distance from the
  user's real position.
- **No fix**: fall back to `simplifiedDistance` (distance from the map centre), which is a
  sensible meaning in its own right.
- Format: `< 1 km` -> metres rounded to 10 (`850 m`); otherwise one decimal (`11,5 km`),
  Czech decimal comma via the app's existing culture handling.

### Result icons - use `BitmapImage`, not the sprite pipeline

Results carry `icon: { "1": url20px, "2": url40px, "3": url80px }` on **`d48-a.sdn.cz`**, not
mapy.cz. Two consequences:

- `ProxySettings.Apply` only rewrites `mapy.cz`/`mapy.com` hosts, so these go **direct** - which
  is correct and already proven: `PlacePage` loads its preview photo from the same CDN family
  via `new BitmapImage(new Uri(url))` and it works on-device.
- Use that same one-liner. `PoiModule`'s elaborate fetch/decode/**premultiply**/`WriteableBitmap`
  path exists because it feeds the sprite pipeline; for ordinary XAML `Image`s, XAML's own
  decoder handles PNG alpha correctly. (If a search icon ever *does* come out with a beige box
  behind it, that's the premultiplied-alpha bug documented in `ResolveIconImage` - but it should
  not arise here.)
- Pick the `"2"` (40px) URL for 48px rows.

### Pin count

`SearchOptions.Limit` is 200 (the captured value). Do **not** draw 200 pins on this hardware -
cap the map at the **top ~30** by relevance (the response is pre-sorted; `relevance` descending
was confirmed in the capture) while letting the drawer scroll through more. Results also carry
`inVP` ("in viewport"), useful later if in-view results should be preferred.

### Where does the map go after a search?

Results can be well outside the current view (the Opava hit was 11 km from the search centre).
Recommendation: after a search, **fit the map to the bbox of the pins actually drawn**, clamped
to a minimum zoom so a nationwide spread doesn't zoom out to the whole country, and offset for
the drawer (§D). This needs a small `MapViewTransform` addition - the class currently has
`CenterOnGps(lat,lon,zoom)` and `ZoomBy` but no fit-to-bounds; zoom is integer in this app, so
fitting means "largest integer zoom whose viewport still contains the bbox".

## Threading

All three network calls (`SearchSuggest`, `SearchFinal`, and any icon fetch) block on WinRT
tasks. From the panel's code-behind, use the `IBackgroundRunner` handed in at `Initialize`
(**not** raw `Task.Run` - `IBackgroundRunner`'s own doc comment explains it exists specifically
because an exception escaping `Task.Run` is silently discarded and leaves in-flight flags
stuck), then marshal back through `IDispatcher.RunOnUiThread` before touching XAML.

Guard against out-of-order responses: keep a monotonically increasing request id per keystroke/
submit and drop any response whose id isn't the latest, or a slow suggest for "mc" will
overwrite the dropdown for "mcdonalds".

## Build order

1. **`SearchPinsModule`** + the four messages + `MapPage` registration. Verify with a hardcoded
   two-item list: pins appear at the right coordinates, stay glued while panning/**rotating**,
   and taps hit the right one.
2. **Real search box** in `TopBar` (`TextBox`, ✕, Enter) + wire `SearchFinal` -> log the result
   count. No UI surfaces yet.
3. **Drawer** (state 3) + pin/row selection round trip (3 <-> 4 with a placeholder card).
4. **Card** (state 4) with both buttons; verify **Detail** opens `PlacePage` correctly.
5. **Suggestion dropdown** (state 2), including the suggestion -> state 4 shortcut. Done -
   `SuggestClient`'s field names are now verified against real captures
   (`br4-research/searchdata/suggest-*-sample.json`), fixing a real on-device bug the first
   guessed shape had (blank rows - see PHONE-SEARCH-PLAN.md's "Suggest request/response shape").
6. **Polish**: back-button unwinding, fit-to-bounds, distance-from-GPS, drawer offset centering.

## Verification

1. Build clean (only the pre-existing `APPX1619`/`TargetPlatformMinVersion` packaging error).
2. Search "mcdonalds" - pins appear, drawer lists rows with icon, name, address, distance.
3. **Rotate the map** with the drawer open - pins stay glued to their real positions and stay
   upright; this is the single best test that the map-space/screen-space split is right.
4. Tap a pin -> drawer becomes the card, other pins disappear, selected pin visible above the
   card (not hidden behind it).
5. Tap **Zpět** -> drawer and all pins return, scrolled to the same place.
6. Tap **Detail** -> `PlacePage` opens with the correct title/coords, and **does not crash**
   (the `NavigateOnFreshDispatcherTurn` path).
7. Type into the box -> suggestions appear after the debounce; tap a place suggestion -> goes
   straight to the card, no drawer.
8. Hardware **back** from card -> drawer; from drawer -> idle map; from idle -> app exits.
9. Airplane mode - suggest and search both degrade to "nothing found", no crash.
10. GPS off - distances still render, measured from the map centre instead of the user.
