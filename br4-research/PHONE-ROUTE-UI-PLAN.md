# Plan: route planning UI

Sits on `PHONE-ROUTE-BACKEND-PLAN.md`. Covers the screens: hooking PlacePage's existing Trasa
button, a plan screen, a results list, and the map's route overlay + live navigation panel.

## Scope: navigation is MHD + walking only

Explicit decision (2026-09-11): **live navigation is built for public transport and walking.** Car,
bike and boat routes stay *plannable and drawable* - the mode picker offers them, the blue line
renders, the totals panel works - but they get **no turn guidance**. Driving navigation is deferred
until someone actually wants it.

This is a much better place to stand than it sounds, because of the next section.

## Why that scope makes the hard problem go away

`PHONE-ROUTE-PLANNING-FORMAT.md` records that a car/bike/walk leg contains exactly
`closures, geometry, id, length, pois, poisTitle, route_part_id, status, time, warnings` -
**no maneuver list, no street names, no junction data**. "Za 300 m odbočte vpravo na Nádražní" is
not buildable from the route response, and that would be a serious problem for driving guidance,
where a mistimed instruction means a missed exit at 90 km/h.

For the two modes actually in scope it barely matters:

- **Public transport is fully supported.** `items[]` + `tripData[]` carry every stop, every time,
  every line, plus live delays - everything "vystupte za 3 zastávky, Anděl" needs. The richest nav
  panel is the one with the best data behind it.
- **Walking needs distance, not street names.** A walker moves at 5 km/h, can stop, and can look at
  the map. "300 m, then a left" plus the blue line is genuinely enough; street names are a nicety.

So the written-itinerary endpoint (open question below) drops from *blocking* to *nice to have*,
and `ManeuverExtractor` shrinks to the modest thing walking needs.

## Flow

```
PlacePage ──[Trasa]──> RoutePlanPage ──[Hledat]──> results (same page, state 2)
                             ^                            │
                             └──────[Upravit]─────────────┤
                                                    [tap a route]
                                                          │
                                                          v
                                       MapPage + RouteModule (blue line)
                                                + NavigationPanel (bottom)
```

Results live on **the same page as the form**, in a second visual state, rather than a third page.
Editing the search after seeing results is the common case, and this keeps that a state toggle
instead of a back-navigate-and-lose-state. It also keeps the hardware back button meaning
"results → form → PlacePage", which is what a user expects (and this app has already been bitten
by back-button behaviour, see `App.xaml.cs`'s `HardwareButtons_BackPressed`).

## Screen 1 - PlacePage's Trasa button

`PlacePage.xaml.cs` line ~653, `RouteButton_Click`, currently does:

```csharp
await Launcher.LaunchUriAsync(new Uri("bingmaps:?rtp=~pos." + lat + "_" + lon));
```

i.e. it hands off to the external Maps app. Replace with a navigate to `RoutePlanPage`, passing
the place as the **destination**:

```csharp
Frame.Navigate(typeof(RoutePlanPage), new RoutePlanNavigationArgs {
    DestName = _args.Name, DestLat = _args.Lat, DestLon = _args.Lon,
    DestId = _args.Id, DestSource = _args.Source });
```

**Do this via `Dispatcher.RunAsync`** - navigating synchronously from an input handler crashes
natively on this platform ([[wp81-navigate-from-input-handler]]). The existing handler is `async
void` with an `await` before the navigate, which is why it has been fine; a direct
`Frame.Navigate` here would not be.

Keep `id`/`source` if the place has them - `tplanner` wants them alongside the coordinate, and a
POI destination reached from PlacePage always has them.

## Screen 2 - RoutePlanPage, state 1: the form

Same `PageHeaderBand` + accent chrome as PlacePage/ConnectionPage/SettingsPage.

```
┌──────────────────────────────────────┐
│ [header band]  Naplánovat trasu      │
├──────────────────────────────────────┤
│  Odkud                               │
│  ┌────────────────────────────────┐  │
│  │ ◉  Moje poloha                 │  │   <- default when a GPS fix exists
│  └────────────────────────────────┘  │
│  ┌────────────────────────────────┐  │
│  │ 🔍 Zadat místo…                │  │   <- opens the suggest field
│  └────────────────────────────────┘  │
│                              [ ⇅ ]   │   <- swap start/destination
│  Kam                                 │
│  ┌────────────────────────────────┐  │
│  │ Pivnice Jamajka                │  │   <- pre-filled from PlacePage
│  │ Staropramenná 458/23, Praha 5  │  │
│  └────────────────────────────────┘  │
│                                      │
│  Doprava                             │
│  [🚶][🚲][🚗][🚌][⛵]                 │   <- 5 modes, one selected
│                                      │
│  ┌── only when 🚌 selected ───────┐  │
│  │ Odjezd ▾   Dnes 23:24     [📅] │  │
│  └────────────────────────────────┘  │
│                                      │
│         [    Hledat    ]             │
└──────────────────────────────────────┘
```

**Start point.** Default "Moje poloha" when `GpsMarkerModule` has a fix; otherwise that row is
disabled and the suggest field is focused. Tapping "Zadat místo…" reveals a `TextBox` + suggestion
list driven by the existing `SuggestClient` - **reuse `SearchPanel`'s suggest presentation**
(`SuggestOverlay`/`SuggestListPanel`) rather than writing a second one. This is where
`SuggestClient`'s new `HasRouteTarget`/`RouteId`/`RouteSource` fields (backend plan step 1) get
used: a start point may be an `addr` or `pubt` hit, which the current `HasPlaceId` deliberately
excludes.

**Mode picker.** Five confirmed criterions, no sub-variants and no běžky (see the format doc):

| icon | label | criterion |
|---|---|---|
| 🚶 | Pěšky | 132 |
| 🚲 | Na kole | 121 |
| 🚗 | Autem | 111 |
| 🚌 | MHD | 200 |
| ⛵ | Lodí | 144 |

A horizontal `StackPanel` of toggle buttons, same visual language as `ConnectionPage`'s
`LineSelectorPanel` (outline box = selected) so it does not invent a new control style.

**Date/time row appears only for MHD**, because `datetime`/`index` are PT-only fields. Default
"Odjezd / teď". A `departure`/`arrival` toggle maps to `routeParams.departure`. Remember: picking
an explicit time **omits `index`** - it resets paging.

## Screen 2 - RoutePlanPage, state 2: results

**The two modes behave differently and the UI has to admit it** (format doc §PT paging):

- **car / bike / walk / boat** - one request returns **all** alternatives (2, 2, 3, 1 in the
  captures). Show them all as a list. No paging.
- **MHD** - one request returns **exactly one** connection, and `index` pages between them.

For MHD, **mirror mapy.cz: show one connection at a time with a ‹ Předchozí / Další › pager**, not
a list. Their own UI does exactly this, and it is the right call here for an independent reason -
building a list of three would cost three round trips before anything appeared on screen, on a
device where one FRPC post is already noticeable. One request, one card, page on demand.

```
┌──────────────────────────────────────┐
│ [header]  Praha → Pivnice Jamajka    │
│           🚗 Autem        [Upravit]  │
├──────────────────────────────────────┤
│ ┌──────────────────────────────────┐ │
│ │ 18 min          13,9 km          │ │
│ │ nejrychlejší · ↑191 m ↓96 m      │ │
│ └──────────────────────────────────┘ │
│ ┌──────────────────────────────────┐ │
│ │ 20 min          11,1 km          │ │
│ │ ↑132 m ↓41 m                     │ │
│ └──────────────────────────────────┘ │
└──────────────────────────────────────┘
```

MHD is a single card with a pager. Layout copied from mapy.cz's own, which is compact and reads
well at phone width - one row per leg, line badge left, stops stacked in the middle, times stacked
right:

```
┌──────────────────────────────────────┐
│ ‹ Předchozí spojení   Další spojení › │
├──────────────────────────────────────┤
│  17:55 – 18:06                       │   <- big, bold; the whole-journey span
├──────────────────────────────────────┤
│  Ⓜ    Florenc                 17:55  │
│  B    Anděl                   18:02  │   <- one transit leg = one row
├──────────────────────────────────────┤
│  🚶   do cíle dorazíte za      4 min │   <- trailing walk leg
├──────────────────────────────────────┤
│  1 přestup · 11 min · 36,00 Kč       │
│            [  Jet touto trasou  ]     │
└──────────────────────────────────────┘
```

Mapping to the response: each `items[]` entry with `type == 0` becomes a transit row - the badge is
`vehicleType` (1 bus, 2 tram, 4 metro, 7 train, all confirmed) plus `routeName`; the two stop names
are `startStopName`/`endStopName`; the two times are the leg's `departureISO`/`arrivalISO`. The
boarding direction (`tripData[-1].stopName` - see the format doc, NOT the raw `direction` int and
NOT `endStopName`) is worth a small "směr …" line under the boarding stop on this card too, not
just on the live nav panel - it is the same information a rider checks before getting on. A
trailing `type == 1` walk leg becomes the "do cíle dorazíte za" row from its own duration. An
intermediate walk leg gets the same row shape with the stop it leads to. `type == 2` transfers are
**not** rows - they are already implied by two consecutive transit rows, and mapy.cz does not show
them either.

**A metro-to-metro or metro-to-surface transfer has no exit name or letter** - checked directly,
see the format doc's "Metro exits" section. The connecting walk item does carry a real surfacing
coordinate (`oznEndCoord`), which the map can show as a pin, but no UI slot here should expect text
like "Exit A" - it does not exist in this data. Don't design a card row around it.

`Unknown` vehicle types fall back to a neutral badge rather than an empty gap. Price is `payment[]`
where `type == "price"`, in **CZK as a float** - format `N2` with a `Kč` suffix.

Tapping "Jet touto trasou" → `RoutePlanChanged` and `Frame.GoBack()` to MapPage. For the non-PT
list, tapping the row itself does the same.

### Paging model: `index` is a signed offset, and it is NOT a stable session counter

Confirmed directly in `planroute_data/publictransport_multiple2` (11 requests: an initial search,
three Předchozí clicks, five Další clicks). **`index` genuinely goes negative** - Předchozí sends
`index -1`, `-2`, `-3`, Další sends `0, 1, 2, 3, 4`. There is no separate backward mechanism to
build; the pager is just `index += 1` / `index -= 1` on a plain integer the UI already owns.

One real trap the capture exposed: **`datetime` is regenerated as *now* on every single request**,
so which connection a given `index` resolves to can drift between clicks as wall-clock time passes.
In the capture, `index 0` resolved to two *different* connections nine seconds apart, once real
time crossed the first one's departure. So:

- **do not identify a shown connection by its `index`** - key everything off the response's own
  `departureISO`/`arrivalISO`
- when the user returns to a paging session after any real delay (backgrounding the app, a slow
  network round trip), re-fetch `index 0` rather than trusting a remembered offset still means the
  same connection
- the UI's own state is just "how many steps from the live center am I" - an `int`, reset to 0 on a
  fresh search or a manually chosen departure time
- **mapy.cz's own web frontend visibly has this same glitch** (Předchozí can redisplay the
  connection already shown) - so no retry/detection logic is needed beyond the obvious: if a page
  request comes back with the same `departureISO` already on screen, just don't move the displayed
  card. Matching the reference site's behaviour, not exceeding it.

This is considerably simpler to implement than the anchor-walking scheme an earlier draft of this
plan proposed based on a single capture that didn't yet show negative `index` in use.

## Screen 3 - MapPage with an active route

Two new pieces, both already-established shapes in this codebase.

**Update (2026-09-11, after first on-device test)**: the single blue line was hard to read once a
real MHD trip was on screen (every leg the same colour). `RouteModule` now draws one Polyline PER
SEGMENT - one per car/bike/walk/boat leg, or per non-transfer MHD item - each with its own colour:
walking (standalone or a connecting leg inside an MHD trip) is grey/dashed everywhere it appears;
car/bike/boat each get a flat colour; metro is coloured by its own line letter (A green / B yellow
/ C red, per the user's own real-world colours); tram/bus/train each get one flat colour (no
per-line data exists for those, unlike Prague's 3 metro lines). `RoutePlanChanged`/
`RoutePlanAdopted` both gained a `Criterion` field so `RouteModule` knows which non-transit mode
produced a plan (a car/bike/walk/boat `RouteAlternative` carries no mode marker of its own).

### 3a. `RouteModule` - the route line(s)

`IMapModule` + `IMapOverlay`, band **`MapOverlay` (2)** - above base tiles and terrain, below
`CurvedLabels`/`PointLabels`/`PoiIcons`. That ordering is deliberate: mapy.cz draws the route over
the map but under labels, and burying place names under a fat blue line makes the map unreadable.

Drawing: a XAML `Polyline` (or `Path`) whose `Points` are refreshed from the decimated point list
on `OnViewChanged`. Per the backend plan, that is **cull-to-viewport then filter-by-importance** -
one O(n) pass, under ~100 points on screen at any zoom, no RDP per frame.

Visual: `#FF1E6FD9` blue, `StrokeThickness` ~6 physical px, round caps and joins, plus a slightly
wider white/dark casing underneath for contrast on busy map content (one extra `Polyline` sharing
the same points). Start/end markers reuse `Markers` band conventions.

### 3b. `NavigationPanel` - the bottom overlay

A `Control` hosted in `MapView` alongside `SearchPanel`, following its `DrawerPanel`/`CardPanel`
pattern (bottom-anchored `Border`, collapsible). Two visual variants.

**Walking** (in scope for guidance):

```
┌──────────────────────────────────────┐
│                                      │
│         ⬆   za 350 m                 │   <- geometry-derived maneuver
│                                      │
├──────────────────────────────────────┤
│  12 min      840 m        příchod    │
│                            23:58     │
│                          [ Ukončit ] │
└──────────────────────────────────────┘
```

No street name on the maneuver line - see the scope section. If the itinerary endpoint turns out to
exist, this is the one line that changes.

**Car / bike / boat** (plannable but not guided): the same panel **without the maneuver row** -
totals and an Ukončit button only. The blue line plus remaining time/distance is still useful for
following a planned route by eye, and it costs nothing beyond what walking already needs.

```
┌──────────────────────────────────────┐
│  18 min      13,9 km      příjezd    │
│                            23:58     │
│                          [ Ukončit ] │
└──────────────────────────────────────┘
```

**MHD** - genuinely richer, because the data is there:

```
┌──────────────────────────────────────┐
│  🚋 17  směr Vozovna Kobylisy         │
│  Nastupte na: Anděl, stanoviště A    │
│  Vystoupit: Strossmayerovo nám.       │
│  za 3 zastávky · 23:41               │
│  ────────────────────────────────    │
│  pak 🚌 177 směr Chodov, stan. C  23:45│
├──────────────────────────────────────┤
│  34 min      cíl 23:58   [ Ukončit ] │
└──────────────────────────────────────┘
```

"za 3 zastávky" comes from `tripData[]` filtered to `in == true`, counted from the nearest upcoming
stop. Delays from `info[]` ids 300/302 (`delay` in seconds) shown as `+3 min` in red next to the
time - kept current by `RouteRefresh.RefreshLeg` polling each not-yet-boarded leg roughly every
60s, anchored at that leg's own scheduled departure (see below). During a **walk** leg
(`type == 1`) the panel switches to the car-style distance layout; during a **transfer**
(`type == 2`) it shows "Přestup" plus the next departure.

**When a leg refresh comes back `ChangedTo` a different connection** (the leg's `tripID` no longer
turns up, whether because it was genuinely replaced or because it fell out of the ranking from a
long delay - `RouteRefresh` treats both the same, see below), the panel does not try to keep going
on stale data - it shows "Spojení se změnilo" with a one-tap "Přijmout novou trasu" that swaps in
the freshly found leg (and replans the rest of the trip from there if needed).

**"směr ..." is `tripData[-1].stopName`, not the leg's own `endStopName`** - see the format doc's
"Boarding side" section. They are frequently different: line 17 above is boarded to ride only as
far as Strossmayerovo náměstí, but the sign a rider actually looks for on the platform says
"Vozovna Kobylisy", the line's real terminus. Getting this wrong would have the panel tell someone
to board a sign that doesn't exist at their stop.

**The stand letter (A/B/C at a multi-stand stop, like the user's own real-world experience of
trams) is a SEPARATE field from `startPlatform`, and it lives on the STOP, not the leg** -
`tripData[boardingStopIndex].stCodes[]` where `id == 42`. `startPlatform` being null for a tram
leg does not mean no stand data exists; it is simply the wrong field to look for it in. Verified:
Prague's Kobylisy has tram 10 on stand `'A'` and bus 177 on stand `'C'` from the same named stop.
Fall back to `startPlatform` (trains) only when `stCodes[id==42]` is absent from the boarding
stop's entry - most stops have neither, and the row should just omit the stand clause then rather
than show a stale "stanoviště" label. **Do not confuse it with `stCodes[id==7]`**, which is present
on nearly every stop as a constant `'P'` and carries no positional information at all.

## New shared logic (portable, desktop-testable)

Both go in `MapRender.Shared/Route/` so `Br4Decoder` can test them - same reasoning as the codec.

### `RouteProgress.cs`

Given the route polyline and a GPS fix: nearest point on the polyline, distance along it, and
therefore **distance remaining** and **time remaining** (scale the leg's own `time` by the fraction
left - the response has no per-segment timing). Also an off-route flag on a simple distance
threshold.

Precompute cumulative distances once at route load so each fix is a scan, not a re-integration.
Same rank-once/query-cheap discipline as the polyline ranker.

### `RouteRefresh.cs` (PT only)

Periodic (~60s) live-delay refresh for an active PT trip, plus the missed-connection signal - see
the format doc's "Connection identity" section for what's actually proven here vs. inferred.

**Per-leg, not whole-trip.** Refreshing by replanning the entire remaining journey from wherever
the user currently is breaks down for a leg that hasn't been reached yet: while still riding the
metro toward a transfer stop, "current position" isn't a meaningful search origin for checking
whether the *tram after that* is still on track. Instead, refresh each future leg independently,
using data the original plan already handed over - every `items[]` entry carries its own
`startStopID`/`endStopID` and `departureISO`:

```csharp
public static LegRefreshResult RefreshLeg(long expectedTripId, long startStopId, long endStopId,
                                          DateTime originalDepartureLocal, int maxIndexSteps = 6);
// LegRefreshResult: Found (fresh RouteTransitLeg, same tripID) | ChangedTo (a different leg -
//                   the missed-connection case) | Unknown (maxIndexSteps exhausted, network
//                   failure, etc - caller's cue to just try again next tick)
```

Anchor the search at the leg's **own originally scheduled `departureISO`**, not "now" - a delayed
real vehicle keeps its scheduled slot (only `info[]`'s `delay` field moves), so anchoring on the
original time should keep re-surfacing the same `tripID` reliably, at whatever `index` the delay
list currently puts it. Two waypoints only (`startStopId` → `endStopId`), `criterion 200`,
`departure=true`, `datetime = originalDepartureLocal`. Page `index = 0, 1, 2, …` up to
`maxIndexSteps`, checking each response's first ride leg's `tripID` against `expectedTripId`.

**This is a general trip-planner call, not a lookup-by-ID** - worth being explicit about the risk:
`index 0` for that stop pair might come back with a faster alternative entirely (a different line,
or a walking option) rather than the original vehicle, especially if it is running badly enough
late to fall out of the "best route" ranking. That is exactly why paging is capped rather than
open-ended: **exhausting `maxIndexSteps` without a match is treated identically to finding the
leg replaced** - both mean "the connection you were counting on is no longer a good answer to
'how do I get from A to B from here', go with what the search suggests instead." No separate
detection logic needed for "badly delayed" vs. "actually replaced" - either way the fix is the
same prompt.

**Not directly captured/verified** - every building block here is proven individually (`tripID`
stability, `index`-anchored paging, per-leg `startStopID`/`endStopID` in the response), but this
specific composition (search a mid-journey stop pair on its own, expecting to re-find a known
`tripID`) hasn't been captured as its own HAR. Cheap to check before relying on it: open a
connection with a transfer, wait a few minutes, then manually search just the second leg's own
stop pair at its scheduled time and confirm the same `tripID` reappears.

Runs on the same background-runner discipline as every other network call here
(`_context.Background.Run`); a failed step is silently skipped and retried next tick, same
graceful-miss contract as the rest of this codebase - never blocks the nav panel on a bad refresh.

### `ManeuverExtractor.cs` (walking only)

Walk the polyline, accumulate bearing change, and emit a maneuver where the turn exceeds a
threshold (~35°) - with hysteresis so a curve does not emit twenty maneuvers. Output: position
along route, turn angle, and a direction bucket (sharp left / left / slight left / straight / …).
**Do not fabricate street names.**

Scoped to walking means the tolerances are forgiving: a maneuver announced 20 m early costs a
pedestrian nothing. No lane guidance, no exit numbering, no re-route urgency.

Testable offline against the captured routes: assert the 13 km walk route produces a plausible
maneuver count (tens, not hundreds or zero) and that every maneuver sits at a real bend. The
curvature analysis in the format doc gives the threshold a sane starting point - real turns show up
as 15-45° vertex angles, while 0.5-2° is just a road bending.

## Messages (`Core/Messages.cs`)

Following the existing `ResetRotationRequested` precedent - modules ask, they never reference each
other:

- `PlanRouteRequested { waypoints, criterion, options }` - not used by the UI flow above (the page
  calls the client directly) but needed if a "route to here" map action is ever added
- `RoutePlanChanged { RoutePlan, selectedAlternativeIndex }` - published when the user picks a
  route; `RouteModule` draws, `NavigationPanel` shows
- `RouteCleared` - the Ukončit button
- `GpsFixChanged` - already needed by the GPS work; `NavigationPanel` consumes it to drive progress
- `RouteLegsUpdated { legTripIds -> freshInfo }` - published by whatever drives `RouteRefresh`'s
  timer (likely `RouteModule` itself, off a `DispatcherTimer` alongside its `OnViewChanged` work);
  `NavigationPanel` applies the delay update in place
- `RouteReplanAvailable { RoutePlan }` - published when `RouteRefresh` finds a tracked `tripID`
  missing (the missed-connection case); `NavigationPanel` shows the "Spojení se změnilo" prompt

## Ordering

1. **DONE, device-verified** - **PlacePage button → RoutePlanPage.** `RouteButton_Click` now
   navigates to `RoutePlanPage` (via `Dispatcher.RunAsync`, per
   [[wp81-navigate-from-input-handler]]) instead of handing off to the external Maps app.
   `RoutePlanNavigationArgs` carries only the destination - the start point is the page's own job.
2. **DONE, device-verified** - **Form state.** Mode picker (5 criterions), GPS start
   (`Platform.LastKnownGps` - a new static mirror of `GpsFixChanged`, since a plain Page has no
   ModuleBus of its own to read GPS off directly), suggest-based start reusing `SuggestClient`
   (filtered to `HasRouteTarget && HasPosition`), swap button, MHD-only departure time row.
3. **DONE, device-verified** - **Results state, both list (car/bike/walk/boat) and MHD
   pager**, built together rather than as two separate steps - the same page state machine needed
   both to be testable at all. List shows one card per alternative (time/distance/elevation).
   MHD shows the single-card pager with ‹Predchozi/Dalsi› (signed `index`, both directions) and
   the same-`departureISO`-don't-move dedupe guard the format doc calls out.
   "Jet touto trasou" hands the plan to `Platform.PendingRoutePlan` (new static - see its own doc
   comment for why a `Frame.Navigate` parameter can't reach a `NavigationCacheMode="Required"`
   page) and pops the back stack; `MapPage.OnNavigatedTo` (new override) publishes
   `RoutePlanAdopted` (new message) on the SAME `ModuleBus` `RouteModule` already listens on -
   `RouteModule` gained a fourth subscription for this, adopting the plan with no second FRPC call.
4. **DONE, device-verified** - **`RouteModule`** - route line(s) on the map. Built in the backend
   session; confirmed working once step 3 gave it a real plan to adopt (line drawn, and later the
   per-segment colouring confirmed too - see "Update" note above). Exact on-device decimation
   point counts vs. the desktop numbers were never separately measured, but the visual result is
   confirmed correct.
5. **DONE (not device-verified)** - **`NavigationPanel`, static** - `Controls/NavigationPanel.xaml`,
   hosted as MapView's last child (after SearchPanel). Totals only (time, distance, and a real
   arrival - MHD reads its own last item's `arrivalISO` rather than "now + totalTime", since a
   scheduled connection's stated arrival can differ from that naive estimate). No live GPS - just
   subscribes `RoutePlanChanged`/`RoutePlanFailed`/`RoutePlanCleared`, same non-module bus wiring
   SearchPanel already uses. Publishes `BottomPanelHeightChanged` on show/hide so `GpsButtonModule`
   shifts up while it's showing, same convention SearchPanel's own drawer/card already follow.
   "Ukončit" publishes `RoutePlanCleared`, which `RouteModule` already handled from the backend
   session (clears state, removes the line) - this is the first thing that actually triggers it.
   Works for every mode, including the unguided ones, per the step's own scope.
6. **DONE (not device-verified)** - **`RouteProgress`** - `MapRender.Shared/Route/RouteProgress.cs`
   (portable, desktop-gated: `routeprogresstest` checks nearest-point/remaining-distance/
   remaining-time/off-route maths against the real walk and car captures - fix-at-start ≈ full
   length, fix-at-end ≈ 0, monotonic decrease walking vertex-to-vertex, a 100 m synthetic offset
   correctly measured and flagged off-route). `RouteModule` now also tracks a flat, gap-bridged
   concatenation of every drawn segment (separate from the per-segment colour list) with
   precomputed cumulative distances, subscribes `GpsFixChanged`, and publishes the new
   `RouteProgressChanged` on every fix while a plan is active. `NavigationPanel` swaps its static
   totals for these live numbers once they start arriving, shows a "mimo trasu" line when
   off-route, and - for every mode EXCEPT MHD - recomputes the shown arrival time from live
   remaining time too (MHD's arrival stays pinned to the plan's own scheduled value, since that's
   a real timetable entry, not a "keep going at this pace" estimate).
7. **DONE (not device-verified)** - **PT nav panel variant** - stops-to-exit, transfers, delays
   (static, from the plan already fetched). `RoutePlan.RouteTransitLeg` gained `StopsToAlight`
   ("za N zastavek" - count of `tripData[]` entries with `in==true`, minus 1; pinned in
   `routeparsetest` against real Prague geography: metro C Hlavni nadrazi -> I.P.Pavlova is
   genuinely 2 stops via Muzeum). `RouteModule` now also tracks which itinerary item each drawn
   point came from (parallel to the progress geometry built in step 6), so a live fix's nearest-
   point resolves to an actual "current leg" - `RouteProgressChanged` carries
   `CurrentTransitItem`/`NextTransitItem`. `NavigationPanel` shows the itinerary preview (current
   leg's vehicle/headsign/boarding-stop-with-stand/alighting-stop/stops-to-go, a divider, then a
   "pak ..." next-leg line) immediately from the plan itself (first non-Transfer item) even before
   any GPS fix arrives, then refines which leg is "current" as fixes come in. A Walk current item
   gets the plan's own "pesky k ..." distance layout instead of the ride card. **Known
   simplification, flagged rather than hidden**: a Transfer item is never shown as "current" -
   standing at a transfer point resolves to whichever neighbouring ride/walk's endpoint is
   physically closer, since transfers carry no geometry to ever be nearest to (a real "Prestup"
   state would need position-aware handling this step doesn't attempt). Live delays (`info[]`
   300/302) are explicitly NOT in this step - that is step 8's `RouteRefresh` job.
   `NavigationPanel`'s fixed `BottomPanelHeightChanged` constant was replaced with a real
   `SizeChanged` measurement, since the itinerary preview's height now varies.
8. **NEXT** - **`RouteRefresh`** - the 60s poll, `tripID` matching, and the "Spojení se změnilo" prompt.
   Deliberately after 7 rather than folded into it - 7 makes the static data useful; this adds
   liveness on top, and is where a re-plan HAR gap (see the format doc) might turn out to matter.
9. **`ManeuverExtractor`** + the walking maneuver line - last, because it is the only piece resting
   on derived rather than served data.

Steps 1-5 stand alone: a route you can plan, see on the map, and read the totals of is already the
bulk of the value. Step 7 comes before 8 deliberately - PT guidance is both more useful here and
better supported than walking maneuvers, so it should not queue behind them.

Car/bike/boat come along for free through step 5 and then stop, by design.

## Bugs found on-device

- **Stale search card left showing after adopting a route** (2026-09-11): reaching RoutePlanPage
  via PlacePage's Trasa button leaves SearchPanel's own selected-result card open underneath;
  nothing ever told it the search was over, so its opaque bottom Border was still visible (looked
  like a stuck "darkened screen") after "Jet touto trasou" returned to the map, sitting under the
  new route line and NavigationPanel. Fixed: `MapView.ClearSearch()` (same cleanup
  `SearchClearButton_Click` already did, now also reachable from outside that file), called from
  `MapPage.OnNavigatedTo` right when it picks up `Platform.PendingRoutePlan`.

## Open questions

- **Does mapy.com have a written-itinerary endpoint?** Its web planner shows step-by-step
  directions, and no capture so far contains them, so it must be a separate call. **Now only a
  nice-to-have**, since driving guidance is out of scope - it would upgrade the walking maneuver
  line from "za 350 m ⬆" to a real street name, nothing more. Revisit if driving navigation ever
  comes back into scope, where it would be close to mandatory.
- **Voice guidance** - out of scope here. WP8.1 has `SpeechSynthesizer`; revisit once the panel
  works.
- **Route line under rotation** - the polyline is in world space and repositioned like any other
  overlay, so rotation should be free; verify on-device with the two-finger gesture, since that is
  where the label work found its rotation bugs.
- **Keeping a route across app restart** - deliberately not planned. PT connections go stale
  within minutes; a "recent routes" feature would need its own design.
