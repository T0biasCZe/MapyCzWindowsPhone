# Public transport stops - reverse-engineering + implementation ideas

Two real captures: `busstop_request/response.txt` (a stop with 2 physical signs, one each
direction of the road) and `trolleybus4_request/response.txt` (a stop with 7 signs - both bus AND
trolleybus poles clustered together, per the user's own screenshot). Decoded with the same
`frpc_decode.pl` used for POI-DETAIL-PROTOCOL.md - see that doc for the mojibake/CRLF capture-
format gotcha, which applies here too.

## The good news: no new wire format

`Source = "pubt"` is just a THIRD value alongside `"base"`/`"firm"` for the exact same `detail`
call this app already implements (`PoiDetailProtocol`) - confirmed byte-for-byte:

```
detail("pubt", 15325535, {fetchPhoto: true, ratios: [...], wikimedia: true, lang: [...]})
```

Nothing about `PoiDetailProtocol.BuildDetailCall`/the FRPC framing needs to change - a `pubt` POI
tapped on the map already carries `Source = "pubt"` via the existing `PoiMarker.Source` plumbing,
so `PlacePage` already CAN fetch this today. What's new is what the response contains and how it
should be shown.

## What one `detail("pubt", id, ...)` call returns

Tapping ONE sign returns data for the WHOLE station, not just that pole - `busstop_response.json`
(the 2-sign example):

- `extend.signs[]` - EVERY physical sign/pole at this station, each `{id, mark: {x=lon, y=lat -
  note the swapped names, NOT "lat"/"lon" like everywhere else}, title, typeId, source:"pubt"}`.
  The 2-sign capture has exactly the 2 signs the user described; the 7-sign capture (see below)
  has all 7. **This is the key the map's own "highlight the sibling signs" behaviour needs** - it
  falls straight out of a `detail` call already made for the place page, no extra fetch needed.
- `extend.station` - a station-GROUP id, distinct from any individual sign's id (not otherwise
  used in the samples - probably an internal grouping key, not something this app needs).
- `extend.transportlines[]` - grouped by mode: `{label: "Autobusy", type: "bus", primary: true,
  lines: [...], lines_count}`. Each `lines[]` entry is one bus/trolleybus LINE NUMBER at this
  station: `{id, title: "285", night: false, departures: [...]}`.
- Each `departures[]` entry is one DIRECTION of that line: `{direction: 1|-1, signId: [15325535],
  terminus: "Svinov nádraží", times: [{time: "2026-09-04T22:09+02:00", trip: 3624811929}, ...]}`.
  `signId` is an array (plural) - which physical sign(s) this direction departs from; in both
  samples it's always exactly one id, but modeled as a list on the wire. `times[]` is a handful
  of upcoming departures in chronological order - sometimes several today (a frequent line),
  sometimes one per day for the next few days (an infrequent one, e.g. last bus of the day) -
  just format/list them as given, no need to interpret the pattern specially.
- `poi.id`/`poi.mark` are the SPECIFIC sign that was actually requested (not the group) - matches
  `PoiDetail.Id`/`Lat`/`Lon` this app already parses generically.
- `review` is present but inert (`review_rating: 0`, `use_rating: false`, `use_total: false`) -
  should be suppressed in the UI for a `pubt` POI, not shown as "0 ★ (0 hodnocení)".
- `typeId` 6001 = "Zastávka autobusu" (bus stop), 6002 = "Zastávka trolejbusu" (trolleybus stop) -
  confirmed from both samples' own `typeName`. A tram stop's typeId is NOT captured here - if this
  gets built, grab one more real capture to confirm rather than guessing a number.

## The other call: batch `description` (lighter, summary-only, likely map-hover-only)

The trolleybus4 capture's REQUEST is a different FRPC method, `description`, whose exact byte
layout wasn't fully resolved (one stray/ambiguous byte near the end of its options struct in this
particular capture - not worth chasing further since the RESPONSE shape alone is enough to know
what it's for and this app doesn't need to build this call for a v1 implementation - see
"Recommendation" below). Structurally:

```
description({pubt: [id, ...]}, {fetchPhoto, ratios: ["1x1"], lang: [...], query: "reviews", ..., wikimedia})
```

i.e. a BATCH version - many pubt ids in one call. Its response (`trolleybus4_response.json`) is
shaped differently from `detail`'s:

- `poi` is an ARRAY (one entry per requested id), not a single struct.
- `extend.signs[]` - same shape as `detail`'s own, all 7 signs for the bigger capture.
- `extend.transportlines[]` - same grouping by mode, but each line is JUST `{title, night,
  sign_id}` - a single scalar `sign_id`, not `direction`/`terminus`/`times`. **No departure times
  at all** - this is a summary ("which lines pass through which specific sign"), not a schedule.

This matches the user's own screenshot description exactly: the desktop map's hover/click panel
shows "lines through THIS specific icon" (filter `transportlines[].lines[]` by `sign_id ==
theHoveredSignId`) above "all lines from this stop" (the same array, unfiltered) - a `sign_id`
per LINE (not per departure direction) is exactly what that two-tier display needs, and matches
the screenshot's line-badges-only appearance (no departure times shown at that stage - those show
per-line for exactly the reason `description`'s response doesn't carry them).

## CORRECTION (later captures): the stand designation, and why `description` IS needed

Three later captures (`svinovmosty_overall_response.txt` = station-level,
`svinovmosty_tram-h1_new_response.txt` = one specific tram pole, plus the user's own knowledge of
which id is which pole) settle where the stand designation ("H1", "L2", or a bare "4"/"7") lives:

- **It is in the ROOT `poi.title` of a `detail`/`description` call for that ONE specific sign id.**
  Confirmed: `detail("pubt", 15201811)` -> `poi.title = "Svinov mosty H1 ♿"`, `typeId 6000`. The
  trolleybus capture agrees (`15202858` -> `"Sad B. Němcové 4"`, the pole the user independently
  confirmed is #4).
- **It is NOT in `extend.signs[].title`** - that array is buggy: every sibling echoes the CLICKED
  sign's own full title. All 9 Svinov signs claim `"Svinov mosty H1 ♿"`.
- **It is NOT in the lookupbox/tile data either** - so "look the siblings up by id in already-
  loaded POI tiles" does NOT work. Verified directly: lookupbox for sign `15202839` gives
  `title: "Svinov mosty"`, no designation.
- **A station-level POI (typeId 6506) has no designation at all** - `detail("pubt", 15202739)` ->
  `"Svinov mosty ♿"`. This is what a search result selects, matching the observed behaviour of
  "highlights all stops, doesn't name a specific one".
- Titles carry an accessibility marker (`♿`) inline - strip or render deliberately, don't leak it
  into a badge.

**This reverses the "skip `description`" recommendation below.** To label sibling poles on a map,
one call per sibling would be N round trips; the batch `description({pubt: [id1, id2, ...]},
opts)` exists precisely to avoid that - it returns `poi[]` with one entry per id, each carrying
its OWN correct designated title. So the real shape is two requests total, regardless of pole
count: one `detail` (schedule for the tapped pole) + one batched `description` (designations for
all siblings, ids taken from that `detail`'s own `extend.signs[]`).

Request byte note: the captures also silently drop `0x00` bytes, which is why
`trolleybus4_request.txt` wouldn't fully parse - its `query: ""` empty string lost the `00` length
byte. Real struct is 6 keys: `{fetchPhoto, ratios, lang, query: "", reviews, wikimedia}`.

### Scale, and the `primary` flag

`svinovmosty_tram-h1_new` is a big real stop: **9 signs, 7 tram lines + 37 bus lines = 44 lines**,
each with 1-2 directions and ~3 upcoming times. A flat "render every line" list is not viable on a
phone. Two things in the data solve it:

- `transportlines[].primary` - `true` for tram, `false` for bus on this TRAM pole. The API is
  saying which mode is relevant to the pole that was actually tapped.
- `departures[].signId` - filter to the tapped sign to get "departures from HERE" vs everything
  else at the station. This is exactly the desktop UI's own two-section split ("Spoje odsud" /
  "Další spoje v okolí" in the user's screenshot).

Also: one sign (`17545819`) is in `signs[]` but referenced by zero departures - don't assume every
sibling has service. And transit stops CAN have photos (this one has `gallery.total: 2`).

## The full timetable: `sheetIntervals` on a DIFFERENT endpoint

Captures: `jizdnirad/H1_Linka19_request/response.txt`, `jizdnirad/H1_Linka3_request/response.txt`
(the two tram lines whose timetable the web UI opens when a connection row is clicked). This is
the "jízdní řád" screen - a full per-line, per-direction, per-day-type departure grid, which the
`detail` response does NOT contain (that one only carries ~3 upcoming times per direction).

**Different endpoint, same FRPC framing** (`jr` = jízdní řád):

```
POST https://mapy.com/api/jrpoifrpc/
sheetIntervals(signId: int, lineId: string, direction: int, {lang: ["cs","sk","en"]})
```

Real decoded calls:

```
sheetIntervals(15201811, "L19D1",  1, {lang: [...]})
sheetIntervals(15201811, "L3D1",  -1, {lang: [...]})
```

Every argument is already in hand from the `detail` response - no new identifiers to discover:
`signId` is the tapped sign, `lineId` is `transportlines[].lines[].id`, and `direction` is
`departures[].direction` (the same `1`/`-1` values). Switching direction in the web UI's "Změnit
směr" button is just the same call with the sign flipped.

### Response shape (`sheet`)

```
sheet: {
  agencies:   [{name: "DPO", url: "http://www.dpo.cz"}],   // "Dopravce: DPO"
  direction:  1,
  routeTitle: "19",              // line number
  routeNight: true,              // same night-line flag as transportlines[].lines[].night
  stopID:     [15201811],        // the sign this sheet was requested for
  stopTitle:  "Svinov mosty H1 ♿",   // designation again - a 2nd source for the tapped sign
  origins:    [],
  intervals: [                   // VALIDITY PERIODS - the "Platnost / do 31. 10." tabs
    {
      validFromISO: "2026-09-04T00:00:00+02:00",
      validToISO:   "2026-10-31T01:00:00+01:00",
      stopList: [                // the whole route, in order - the left-hand column
        {id, poiId: 6506, title: "Svinov mosty", stopExc: ["1-2","♿"], isStart: true,
         time_run: 8}            // minutes from the CURRENT stop; absent for stops before it
      ],
      timeTables: [              // DAY-TYPE tabs
        {
          title: "Pracovní dny" | "Sobota" | "Neděle" | "28.9." | "28.10.",
          active: true,          // which tab to open by default
          timeTableExc: ["Všechny spoje zajišťuje nízkopodlažní vozidlo."],
          hours: [{hour: 23, minutes: [{departureMinute: 16,
                                        departureExc: [{letter: "a"}]}]}]
        }
      ],
      exceptionList: [           // the footnote legend under the grid
        {letter: "a", text: "Nejede 31.10.2026."},
        {letter: "♿", text: "Zastávka je bezbariérově přístupná"},
        {letter: "1-2", text: "Tarifní pásmo 1-2"}
      ]
    }
  ]
}
```

Everything in the reference screenshot maps 1:1: the hour rows are `hours[]`, each minute's
superscript letters are `departureExc[].letter` resolved against `exceptionList`, the route column
is `stopList[]` (with `isStart: true` marking the bolded current stop and `time_run` giving the
"+N minutes" figures shown only for stops AFTER it), the day tabs are `timeTables[].title`, and
the validity tab is the `intervals[]` entry itself. The green-highlighted row in the screenshot is
just the current hour - client-side, not in the data.

Note `stopList[].poiId` is `6506` (the station-group typeId) on every entry, not a per-stop id -
`id` is the real per-stop identifier there.

## Superseded recommendation (kept for context): skip `description`, build only on `detail`

`detail()` alone already contains every field needed for both features asked for:

1. **"Renders a separate icon for each side of the road / direction"** - already true today with
   ZERO new code. Each sign in `extend.signs[]` is its own real POI with its own distinct lat/lon
   in the underlying `/poiagg` lookupbox data PoiModule already renders from - nothing about
   PoiModule's per-marker rendering needs to change for this part.
2. **"Clicking one highlights all the separate stops [in its group]"** - achievable from
   `detail`'s own `extend.signs[]`, fetched at tap time (the same request PlacePage already needs
   to make for its own content) - no separate/earlier `description` call needed just to know
   group membership.
3. **"The place window renders all lines through this stop, with departure times"** - directly
   `extend.transportlines[]` -> `lines[]` -> `departures[]` from the SAME `detail` response.
4. **"When [a specific icon] is hovered, highlights which lines run from it"** - `departures[].
   signId` already ties every direction to a specific sign id, from the SAME `detail` response -
   filtering client-side by "does this departure's signId include the currently-focused sign" is
   enough, no separate per-sign summary fetch required.

`description`'s only real advantage over calling `detail` per sign is fetching a whole CLUSTER OF
STOPS' summaries in one batch round trip (useful for the desktop web map's live hover-over-any-
pin-on-screen interaction) - not needed here since this app's design already centers on "user
taps ONE icon -> full place page for THAT stop's whole group", not a hover-preview over many
stops at once. Worth revisiting only if a live on-map highlight-without-navigating interaction
(see Stage 3 below) turns out to want it.

## Implementation ideas (SUPERSEDED - see TRANSIT-UI-PLAN.md)

The staged sketch that used to live here predated the user's own concrete design and the
`sheetIntervals` capture, so it is gone rather than left to rot alongside a newer plan that
contradicts it. The real UI plan - screens, layout, field mapping, the street-labels setting,
build order - is `TRANSIT-UI-PLAN.md` in this folder. This document stays the wire-level
reference it always was.

One conclusion from that sketch does still hold and is worth keeping here: rendering a separate
icon per sign needs NO new code, because each sign is already its own POI with its own lat/lon in
the lookupbox data `PoiModule` renders from today.

## Open items / not yet confirmed

- Tram stop typeId - not captured; grab a real tram-stop capture before assuming a number for it.
- Whether `extend.signs[]`'s `mark.x`/`mark.y` (lon/lat, note the swapped field NAMES vs every
  other POI's `mark.lat`/`mark.lon`) is consistent across every `pubt` capture or was specific to
  these two - `PoiDetail`'s parsing should handle both key spellings defensively if this turns out
  to vary.
- Whether `PoiIconCatalog` already has sensible distinct icons for typeId 6001/6002 - worth a
  quick on-device check once Stage 1 renders real stops (a missing icon just means a blank/
  fallback marker, not a crash, per `ResolveIconImage`'s own graceful-miss design, but worth
  knowing).
