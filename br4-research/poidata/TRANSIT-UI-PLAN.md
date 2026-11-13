# Transit stops - UI layout plan

Wire-level findings this builds on live in `POI-DETAIL-PROTOCOL.md` and
`POI-TRANSIT-STOPS-PLAN.md` (the `detail` / batch `description` / `sheetIntervals` calls, the
`signs[]` title bug, the `primary` and `night` flags). This doc is only about what the user sees
and which existing pieces render it.

Design agreed with the user, following mapy.cz's own web layout adapted to a 480x800 DIP phone.

## Navigation flow

```
MapView (map)
  └─ tap a pubt POI icon
       └─ PlacePage  [transit variant]      ← detail("pubt", signId)
            ├─ "Zobrazit stanoviště" ─────┐
            └─ tap a connection row       │
                 └─ ConnectionPage        │  ← sheetIntervals(signId, lineId, direction)
                      └─ "Zobrazit stanoviště" (this sign highlighted)
                                          │
                                          ▼
                                   StopMapPage        ← no network, all data passed in
```

`StopMapPage` is reached from two places and takes an optional "highlight this one sign" argument -
that is the only difference between the two entries.

## Setting: street labels on the stop map

New `Core/StopMapSettings.cs`, same shape as the existing `HillshadeSettings`/`TileScaleSettings`
(static `Load()`/`Save()` over `ApplicationData`), surfaced as a `ToggleSwitch` on `SettingsPage`
next to the hillshade one. **Default OFF.**

This is genuinely a one-line conditional because `MapView.Initialize` already takes an arbitrary
module array - "with labels" and "without labels" are two different arrays, not two code paths:

```csharp
var modules = new List<IMapModule> { new RendererModule(), new StopSignsModule(signs, highlightId) };
if (StopMapSettings.Load()) modules.Insert(1, new LabelModule());
```

The cost is real and worth stating in the setting's own description text: `LabelModule` is one of
the two background native-interop workers `MapView.TryNavigate` has to wait out before it can
navigate away (see that method's doc comment - a real native crash, not caution). With labels OFF,
`StopMapPage` has no such worker, so entering and leaving it is instant. With labels ON, it
inherits the same navigation wait `MapPage` already has. Nothing needs special-casing for this:
when `LabelModule` isn't registered its `LabelRebuildStateChanged` message simply never fires, so
`_labelsInFlight` stays false on its own.

## Screen 1 - `PlacePage`, transit variant (`Source == "pubt"`)

Branches inside the existing `PlacePage`; photo / opening-hours / facts / review blocks are all
skipped (a stop's `review` is present but inert - `use_rating: false`).

```
┌──────────────────────────────┐
│ Svinov mosty H1          [♿] │  PageHeaderBand, red accent
│ Zastávka tramvaje, autobusu  │  ← titleVars.specification
│ ▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔ │
├──────────────────────────────┤
│ ┌──────────────────────────┐ │
│ │    Zobrazit stanoviště   │ │  → StopMapPage (no sign highlighted)
│ └──────────────────────────┘ │
│                              │
│  ▛▀▀▀▀▀▀▀▜                   │
│  ▌Tramvaje▐  Autobusy        │  ← transportlines[]; primary:true = default
│  ▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀▀ │
│                              │
│ Z TOHOHLE STANOVIŠTĚ         │  ← departures[].signId contains this sign
│  ┌──┐                        │
│  │ 4│ → Martinov             │
│  └──┘   0:41  1:41  2:41     │
│  ┌──┐                        │
│  │19│ → Martinov             │  filled badge = night:true
│  └──┘   1:16  2:16  3:16     │
│  ┌──┐                        │
│  │ 7│ → Poruba, Vřesinská    │
│  └──┘   0:41  1:41  2:41     │
│                              │
│ Z JINÝCH STANOVIŠŤ           │  ← everything else at the station
│  ┌──┐                        │
│  │19│ H3 → Dubina            │  designation shown, since it's elsewhere
│  └──┘    1:00  2:00  3:00    │
│  ┌──┐                        │
│  │ 8│ L2 → Hlavní nádraží    │
│  └──┘    1:00  2:00  3:00    │
└──────────────────────────────┘
  [Trasa]                        ← existing AppBar; no phone/mail/web for a stop
```

Field mapping:

| Element | Source |
|---|---|
| Title | `poi.title` (already carries the designation) |
| Subtitle | `titleVars.specification` |
| `♿` badge | the `♿` character in the title - strip it out and render as a badge, don't leave it inline |
| Mode tabs | `transportlines[]` `label`; open the `primary: true` group |
| Section split | `departures[].signId` contains the tapped sign id, or not |
| Line badge | `lines[].title`; filled when `lines[].night` |
| Direction | `departures[].terminus` |
| Times | `departures[].times[].time`, HH:mm; prefix a day when not today |
| Row's designation | from the batch `description` result, keyed by `signId` |

Two mode groups max in practice (tram+bus, or bus+trolleybus), so a simple two/three-item
segmented header is enough - no need for a `Pivot`, which would want to own the whole page and
fight the header band.

Rows are tappable → `ConnectionPage`.

## Screen 2 - `StopMapPage`

The `MapView` control reused with a reduced module array (see the setting above). No search bar,
no hamburger, no zoom buttons, no other POIs - just base tiles plus this station's own signs.

```
┌──────────────────────────────┐
│ ◄  Svinov mosty              │  slim translucent bar, MapView TopBar style
├──────────────────────────────┤
│                              │
│        ╱▔▔╲                  │
│   ┌──┐╱    ╲    ┌──┐         │
│   │H3│      ╲   │L2│         │  each sign = icon + designation label
│   └──┘       ╲  └──┘         │
│                ╲             │
│        ┏━━┓     ╲            │
│        ┃H1┃      ╲──────     │  highlighted sign (when arrived from a
│        ┗━━┛                  │  connection): larger + full colour,
│                  ┌──┐        │  others dimmed/greyscale
│                  │ 4│        │
│                  └──┘        │
│                              │
└──────────────────────────────┘
```

- New `StopSignsModule : IMapModule, IMapOverlay`, `Band = Markers` (above `PoiIcons`). Upright
  sibling canvas, same `RotateAroundViewportCenter` per-element positioning `PoiModule` already
  uses - see that module's own doc comment.
- Takes the sign list `(id, lat, lon, designation)` at construction; **no network at all** on this
  page. `PlacePage` fetches the batch `description` while the user reads the schedule and passes
  the resolved list as the navigation parameter.
- Initial view: centre on the signs' bounding box, zoom to fit with a margin. A station can span
  ~300m (Svinov mosty spans ~9 poles), so a fixed zoom would clip.
- Highlight mode: the highlighted sign renders at ~1.4x with full colour; the others at normal
  size, dimmed. True greyscale is cheap here rather than only lowering opacity - `PoiModule`'s
  `ResolveIconImage` already walks icon pixels one by one to premultiply alpha, so a luminance
  pass (`0.299r + 0.587g + 0.114b`) in the same loop is a few extra lines, no new machinery.
- `MapView` needs a `ChromeVisible` property collapsing `TopBar`, `MenuOverlay` and the zoom
  `StackPanel` (that panel currently has no `x:Name` - it needs one).

## Screen 3 - `ConnectionPage` (full timetable)

From `sheetIntervals(signId, lineId, direction, …)`. The web's two-column layout (route list beside
the departure grid) does not fit 480 DIP, so both become collapsible sections stacked under a line
selector.

```
┌──────────────────────────────┐
│ Svinov mosty H1              │  PageHeaderBand, red accent
│ ▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔ │
├──────────────────────────────┤
│  3   4   7  ┃8┃  11  17 ▐19▌ │  line selector - switches WITHOUT going back
│                              │  ┃8┃ = selected, ▐19▌ = filled (night:true)
│ Poruba, Vřesinská            │
│        → Hlavní nádraží   ⇄  │  tap to flip direction
│ Platnost do 31. 10.          │
├──────────────────────────────┤
│ ▸ ZASTÁVKY NA TRASE      (21)│  collapsed by default
├──────────────────────────────┤
│ ▾ ODJEZDY                    │  expanded by default
│ ┃Pracovní dny┃ So  Ne  28.9. │  day-type strip, scrolls if it overflows
│                              │
│   2 │ 00*                    │
│   3 │ 00* 18                 │
│   4 │ 00* 12ᵃ 25ᵇ 27ᶜ 35ᵇ    │  wrapped; superscripts = departureExc
│     │ 36ᵈ 38 46 47ᵃ 56ᵃ 57ᵉ  │
│ ╭──────────────────────────╮ │
│ │ 5 │ 06 07ᵉ 16 17ᵉ 26 27ᵉ │ │  ← current hour, tinted
│ │   │ 36 37ᵉ 46 47ᵉ 55 57ᵉ │ │     47 in bold = next departure
│ ╰──────────────────────────╯ │
│   6 │ 00 05 07ᵃ 10 15 17ᵉ    │
│  ⋮                           │
│                              │
│ a – Jede v pondělí, úterý…   │  exceptionList[]
│ ♿ – Spoj s bezbariérově…    │
│ Všechny spoje zajišťuje…     │  timeTableExc[]
│ Dopravce: DPO                │  agencies[]
├──────────────────────────────┤
│ ┌──────────────────────────┐ │
│ │    Zobrazit stanoviště   │ │  → StopMapPage, THIS sign highlighted
│ └──────────────────────────┘ │
└──────────────────────────────┘
```

### Line selector

The same row the web shows (`3 4 7 8 11 17 19`), sorted numerically by `lines[].title`. Source is
the `detail` response's `transportlines[]` for the active mode - **passed in as a navigation
argument, not re-fetched**, since `PlacePage` already holds it. Selecting a different line issues a
fresh `sheetIntervals` with that line's `id` and a direction taken from its own
`departures[0].direction` (a line's directions are its own; there is no shared direction state).

Two independent visual states that can coexist, exactly as on the web: **selected** = outlined box,
**night** = filled. Note `lines[].id` ("L19D1") is constant per line and is NOT the direction -
`L3D1` was really requested with direction `-1`. Always pass `id` verbatim and `direction`
separately.

Tapping the direction line flips it (same call, negated direction) - more compact on a phone than
the web's separate "Změnit směr" button.

### Section 1 - `ZASTÁVKY NA TRASE` (collapsed by default)

`stopList[]` in order. `isStart: true` marks the current stop; **everything before that index is
greyed**, the current one is highlighted, and everything after shows its `time_run` as `+N min`.

Confirmed against the captures: `time_run` is absent both on the `isStart` entry AND on every stop
before it, so `isStart` is the only reliable split point - do not try to infer the current stop
from `time_run` being present.

```
│   Dubina                1-2 ♿│  grey - already passed
│   Václava Jiřikovského  1-2 ♿│
│   Nová Ves vodárna      1-2 ♿│
│ ● Svinov mosty          1-2 ♿│  isStart - highlighted
│   Třebovice, OC     +1  1-2 ♿│  time_run
│   Třebovická        +3  1-2 ♿│
```

Collapsed by default despite being listed first: a 21-stop route above a 20-hour grid would push
the departures - the thing actually being looked up - off the bottom of the screen.

### Section 2 - `ODJEZDY` (expanded by default)

One row per `hours[]` entry: the hour, then its `minutes[]` wrapped.

Day-type (`timeTables[]`) is a plain horizontal strip of tappable labels, opening on the
`active: true` one - not a dropdown. The real set measures ~370px for the five-item case
(`Pracovní dny / Sobota / Neděle / 28.9. / 28.10.`), so it fits a phone width with room to spare
even at a larger touch-friendly font.

Put it in a horizontally scrolling container anyway - not for the common case, but because the
holiday entries are date-driven and unbounded: a late-December sheet can carry `24.12. / 25.12. /
26.12. / 31.12. / 1.1.` on top of the three weekday types. Scrolling degrades gracefully where
clipping would silently hide day types.

**Rendering note that matters:** a single day-type can hold ~20 hours x ~20 departures = several
hundred minute entries, and a `TextBlock` per minute would land squarely in the "wrong primitive at
this volume" trap `LabelModule` already learned the hard way (~4700 elements, 800ms rebuilds,
~4fps). Use **one wrapping `TextBlock` per hour row with inline `Run`s** for the minute + its
superscript letters - `Run` is not a `UIElement`, so an hour row costs one element instead of
forty, and the whole grid is ~20 elements.

### Next-departure highlight

Highlight the current hour's row and bold the specific next `departureMinute`.

**The trap: `hours[]` is service-day ordered, not clock-sorted.** Verified in both captures - the
night line 19 runs `22, 23, 0, 1, 2, 3, 4, 5, 6` and even the ordinary day line 3 runs
`2 … 23, 0, 1`. So a naive `hour >= DateTime.Now.Hour` scan is wrong: hours `0`/`1` sit at the END
of the array and mean *after midnight*, while `22` at the start means this evening.

Walk the array by index instead:

```
idx = hours.FindIndex(h => h.hour == DateTime.Now.Hour)
  if idx < 0        → no highlight (this line isn't running at this hour)
  else              → first minute >= DateTime.Now.Minute within hours[idx];
                      if none, the first minute of hours[idx+1], idx+2, … (array order)
                      if the array runs out → no highlight
```

Each hour value appears at most once in both captures, so matching by value is unambiguous.

**Guard: only highlight when the selected day-type is the `active: true` one.** If the user has
switched to "Sobota" on a Wednesday, "next departure" is meaningless and nothing should be marked.

`intervals[]` usually has a single entry; only show a validity selector when there is more than
one - otherwise render it as the plain "Platnost do …" line shown in the mockup.
## Files touched

New:
- `Core/StopMapSettings.cs`
- `Modules/Poi/StopSignsModule.cs`
- `Pages/StopMapPage.xaml(.cs)`
- `Pages/ConnectionPage.xaml(.cs)`
- `Pages/StopMapNavigationArgs.cs`, `Pages/ConnectionNavigationArgs.cs`
- `MapRender.Shared/Poi/PoiTimetable.cs` + `PoiTimetableProtocol.cs` (`sheetIntervals`)

Modified:
- `MapRender.Shared/Poi/PoiDetail.cs` - add `Signs[]` and `TransportLines[]`
- `Pages/PlacePage.xaml(.cs)` - transit branch
- `Pages/SettingsPage.xaml(.cs)` - the street-labels toggle
- `Map/MapView.xaml(.cs)` - `ChromeVisible`; `x:Name` on the zoom `StackPanel`
- `MapyCzWpClientRT.csproj`

## Suggested build order

1. `PoiDetail.Signs`/`TransportLines` parsing + `PlacePage` transit branch (schedule visible, the
   "Zobrazit stanoviště" button inert). Verifiable on a device on its own.
2. `sheetIntervals` protocol + `ConnectionPage`. The largest single piece of UI.
3. `StopSignsModule` + `StopMapPage` + the batch `description` designation fetch, wired to both
   entry points.
4. `StopMapSettings` toggle.
