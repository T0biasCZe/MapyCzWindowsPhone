# mapy.cz route planning: reverse-engineered wire format

Source captures: `br4-research/planroute_data/` (car, public transport, and walk searches, plus the
two `suggest` calls that picked the endpoints, plus a **HAR of a 4-mode public transport trip** -
walk + regional train + long-distance train + metro + tram). Everything below was derived from
those files and **validated numerically against them** - see "Validation" at the end for exactly
what was proven and what is still inferred.

The HAR (`mapy.com_api_tplanner_Archive [26-09-10 20-08-34].har`) is the good capture: its request
body survives intact (the plain-text `searchroute_*.txt` ones do not - see "Capture quality"), so
**the request format below is decoded from real bytes, not inferred.**

## The flow, end to end

Three separate services, in this order:

| step | endpoint | protocol |
|---|---|---|
| 1. pick start/end | `GET https://mapy.com/api/suggest/` | plain **JSON** |
| 2. plan the route | `POST https://mapy.com/api/tplanner` | **FRPC**, method `alterRoute` |
| (noise) | `POST https://mapy.com/api/mapybox-ng/` | FRPC `settings.set` - saves the last-used criterion as a user preference. **Not needed.** |

`suggest` hands back the `(id, source, lat, lon)` that step 2 needs. Nothing else in the flow
requires a session or cookie as far as the captures show.

## 1. Suggest (choosing the endpoints)

```
GET /api/suggest/?count=8&phrase=pivnice%20jamajka
      &lon=16.3092041&lat=49.7741696&zoom=9        # map centre, biases results
      &lang=cs,sk,en&personalize=1&pubtBoost=1
      &userLat=50.131344&userLon=14.516507&userAccuracy=500   # optional, GPS
```

Plain JSON. `result[]`, each with `category` (`address_cz`, `premise`, `premise_osm`,
`pubtran_cz`, ...) and a fat `userData`. The four fields that matter downstream:

- **`userData.id`** - e.g. `12985655`
- **`userData.source`** - `firm` / `addr` / `osm` / `pubt` / ...
- **`userData.latitude` / `.longitude`**

Plus `suggestFirstRow` / `suggestSecondRow` for display, `poiTypeId`, `bbox`, `iconType`.

`pubtBoost=1` promotes public-transport stops; worth setting only for the PT mode.

## 2. tplanner - FRPC method `alterRoute`

```
POST https://mapy.com/api/tplanner
Content-Type: application/x-frpc
Accept: application/x-frpc
```

Two arguments. Here is a **real, byte-verified request** (the HAR's, 426 bytes, decoded whole):

```json
{"method":"alterRoute","args":[
  [ {"id":11188625,"source":"addr","geometry":"9pYo9xWsm7",
     "descParams":{"fetchPhoto":true,"ratios":["3x2"],"lang":["cs","sk","en"],"wikimedia":true},
     "routeParams":{"criterion":200,"datetime":"2026-09-10T18:08:15","departure":true,"index":0}},
    {"id":12985655,"source":"firm","geometry":"9gzjpxXsXH",
     "descParams":{"fetchPhoto":true,"ratios":["3x2"],"lang":["cs","sk","en"],"wikimedia":true},
     "favoriteId":"0"} ],
  {"tollExcludeCountries":[],"useTraffic":false,"avoidFerries":false,
   "isPlanable":true,"publicPlanable":true,"clientVersion":2} ]}
```

### arg0 - ARRAY of waypoints (start, [via...], end)

Each waypoint is a STRUCT:

| key | type | notes |
|---|---|---|
| `id` | int | from suggest (`12985655`) |
| `source` | string | from suggest (`firm`, `addr`, ...) |
| `geometry` | string | **10-char coordinate code** - see §4. This is the actual position; `id`/`source` only drive the name/photo lookup |
| `descParams` | struct | `{fetchPhoto: bool, ratios: ["3x2"], lang: ["cs","sk","en"], wikimedia: bool}` - purely about the description/photo the server attaches back. Note the request asks for **one** ratio; the response comes back with both `3x2` and `1x1` anyway |
| `routeParams` | struct | **first waypoint only** - see below |
| `favoriteId` | string | seen as `"0"` on the **last** waypoint only. Presumably "this destination is saved favourite N"; `"0"` = not a favourite. Safe to omit or send `"0"` |

`routeParams` (on the first waypoint only, confirmed by the response echo - only `routes[0]`
carries it back):

| key | type | notes |
|---|---|---|
| `criterion` | int | transport mode + preference, see §3 |
| `departure` | bool | `true` = the datetime is a departure time, `false` = arrival |
| `datetime` | string | **public transport only**, local time, no zone: `2026-09-10T10:00:01` |
| `index` | int | **public transport only** - the connection pager, see below |

#### Public transport returns ONE connection per request - `index` pages through them

This is the single biggest behavioural difference between PT and every other mode, and it shapes
any UI built on top. Verified in `planroute_data/publictransitroute_multiple`, five consecutive
requests captured while clicking "next connection":

| request | `routeParams` | departs | transfers | vehicles |
|---|---|---|---|---|
| 1 | `criterion 200, departure true, datetime 23:23:10, index 0` | 23:24 | 2 | 12 → 17 → 177 |
| 2 | `… datetime 23:23:17, index 1` | 23:27 | 1 | B → C |
| 3 | `… datetime 23:23:19, index 2` | 23:33 | 0 | 10 |
| 4 | `… datetime 23:23:21, index 3` | 23:37 | 1 | B → C |
| 5 | `criterion 200, datetime 2026-09-14T00:23:27, departure true` | 00:30 | 1 | 98 → 93 |

- **every PT response carries exactly one `altRoutes` entry.** Car/bike/walk return 2-3
  alternatives from a single request; PT does not. To show a list of N departures you must issue
  **N requests**, `index` 0..N-1.
- the two fields are **anchor + offset**: `datetime` says "connections around here", `index` says
  "the Nth one relative to that anchor". `datetime` is regenerated as *now* on each click and does
  not advance.
- **`index` genuinely goes negative** - confirmed directly in `planroute_data/publictransport_multiple2`
  (11 requests: search, three Předchozí clicks taking `index` to -1, -2, -3, then five Další clicks
  from there). This corrects an earlier draft of this document, which guessed - wrongly - that
  "previous" walks `datetime` backward instead. It does not; `index` is simply signed and the
  server resolves negative offsets against the live anchor.
- **`index` does NOT persist as a plain counter you increment/decrement client-side** - each click
  regenerates `datetime` to *now* and re-sends `index` relative to that fresh anchor. Concretely,
  from that same capture: three Předchozí clicks reached `index -1, -2, -3` (each on its own fresh
  `datetime`), and the very next Další click went back to `index 0`, **not -2**. So the UI's own
  paging state is "how many steps from center am I", and each request re-anchors on `datetime=now`
  with that same signed `index` - it is not a running total across the whole session.
- **which connection a given `index` resolves to drifts as wall-clock time passes**, because
  `datetime` is regenerated as *now* on every click. In the capture, `index 0` at `07:15:47`
  resolved to the `07:15:10` departure; `index 0` again 15 seconds later, at `07:16:02`, resolved
  to `07:17:10` instead - real time had moved past the first one. (`index -1`/`-2` stayed stable
  across the same gap, since those connections were still safely in the future either way.) The
  practical takeaway: never assume "index N" identifies a fixed connection across requests - always
  key UI state off the response's own `departureISO`, not off the index that produced it.
  **mapy.cz's own web frontend has this same glitch** (user-observed: pressing "Předchozí" can
  redisplay the connection already on screen) - so this is a real property of the server's
  index-relative-to-live-now design, not a client bug to fully paper over. A phone implementation
  should be no more surprised by it than the reference site is; detecting "previous returned the
  same departureISO as before" and just not advancing the display is enough, not a retry loop.
- **`index` works with a manually chosen `datetime` too** - "connections after 19:00" then pages
  with `index` exactly like a "now" search does.
- struct key order/byte size can differ slightly between an initial search and a subsequent page
  (see the 412 vs 404 byte case in the earlier single-page capture) - irrelevant to the server, but
  a byte-exact rebuild test has to reproduce whichever shape it is checking.
- the response echoes `routeParams` back verbatim, `index` included - handy for matching a reply to
  the request that caused it when several are in flight.

### arg1 - STRUCT of options

```
tollExcludeCountries : array   (empty in every capture)
useTraffic           : bool    (false in the verified PT request)
alter                : bool    - present for car and walk, ABSENT for public transport
avoidFerries         : bool
isPlanable           : bool
publicPlanable       : bool
clientVersion        : int     (2)
```

`alter`'s absence from the PT request is now **confirmed against real bytes**, not just readable
text - the verified request above has no such key. It lines up with alternatives being returned:
the car response has **2** `altRoutes`, both PT responses **1**. Still a strong hint rather than
proof, since nobody has flipped it and re-captured.

## 3. Criterion catalogue

`criterion` is the single field that selects the transport mode. **Six are now confirmed from
byte-exact HAR request captures**, each one the mapy.com UI's *default* for that mode unless noted:

| value | mode | source capture |
|---|---|---|
| **111** | car | `planroute_data/car` (HAR) |
| **121** | bicycle | `planroute_data/bike` (HAR) |
| **131** | **walk / fast** | `planroute_data/walk_fast.har` |
| **132** | walk / tourist | `planroute_data/walk` , `walk_tourist.har` |
| **144** | boat / kayak | `planroute_data/kajak_boat` (HAR) |
| **200** | public transport | `planroute_data/mapy.com_api_tplanner_Archive […].har` |

**`131` vs `132` confirmed 2026-09-12** by capturing both walk sub-modes against the same
start/end pair. The two requests are **byte-identical except for the `criterion` value byte**
(`0x83` = 131 fast, `0x84` = 132 tourist), which sits immediately after the literal `criterion` +
FRPC int tag `0x38`. The routes genuinely differ - tourist was **47% longer**
(919 m / 828 s vs 626 m / 564 s over the same pair), i.e. it really does divert onto trails:

| | criterion | length | time |
|---|---|---|---|
| fast (roads, pavements, anything) | 131 | 626 m | 564 s |
| tourist (trails) | 132 | 919 m | 828 s |

Note the app currently hardcodes **132** as its only walk mode (`RoutePlanPage.Modes`), so what
ships today is the *tourist* route - the fast one has never been reachable.

> **Never locate `criterion` by a fixed byte offset.** An earlier version of this section said
> "offset 155", which happens to be true for every 381/392-byte request (the literal always starts
> at 145 there) but is **not a property of the format**. In the 461-byte
> `car_itinerary_3_marianskohorska.har` the waypoint block is longer, the literal starts at 180,
> and byte 155 is unrelated data that read as a plausible-looking `119` - briefly mistaken for an
> undocumented criterion. Always `find("criterion")`, then skip the 9-byte name and the `0x38`
> tag.

Every response returns the menu in `planableCriterions`, but **it is contextual, not a constant**:

```
most captures:                     [111, 115, 113, 123, 122, 121, 124, 125, 131, 132, 133, 134, 144, 200]
car_itinerary_3_marianskohorska:   [111, 115, 113, 123, 122, 121, 124, 125, 131, 132, 133, 134,      200]
```

The Ostrava capture drops **144** (boat) - there is no plannable water route between those points.
So it reports what is plannable *for this request*, and a client must not cache it as a global
mode list. Ordering is otherwise stable; only the PT capture returns `200` first.

The grouping is now well supported - each confirmed value sits in the block its mode implies:

- **11x** car - `111` confirmed; `113`, `115` are its sub-variants. The UI offers **three** car
  options - *Rychlá*, *Rychlá s provozem* (traffic-aware, offered only in CZ/SK/PL/AT/DE/IT/SI/HU)
  and *Krátká*. **Which value is which is still unmapped**: all four car captures to date
  (`car`, `car_route_plus_itinerary`, `car_itinerary_2`, `car_itinerary_3_marianskohorska`) are
  `criterion 111` with `useTraffic: true`, so they are all the *same* option and cannot
  distinguish them. Note `useTraffic` is an independent bool, so "Rychlá s provozem" may well be
  `111 + useTraffic` rather than its own criterion - do not assume a 1:1 criterion mapping.
  Mechanical to settle: pick each of the three in the UI, capture, read `criterion`/`useTraffic`.
- **12x** bicycle - `121` confirmed; `122`-`125` are the road/MTB/touring variants
- **13x** foot - `131` (fast) and `132` (tourist) both confirmed; `133`, `134` still unmapped
- **144** boat / kayak - confirmed
- **200** public transport - confirmed

**Still unmapped: the sub-variants**, because each capture used its mode's default. Getting them is
mechanical - switch the sub-option in the UI, capture, read `routeParams.criterion` back out of the
response. No decoding needed.

**Cross-country skiing (běžky) was not capturable** - the UI would not produce a route for it. It
is almost certainly one of `131`/`133`/`134` (the foot block is the only one with unexplained
room), and the likeliest reason it refused is seasonal//no groomed tracks in the test area rather
than anything about the protocol.

### Mode-specific structural differences

Not every mode sends or returns the same keys. Confirmed across the four mode HARs:

| | car | bike | walk | boat (144) | PT (200) |
|---|---|---|---|---|---|
| `routeParams.departure` | yes | yes | yes | **absent** | yes |
| `routeParams.datetime` / `index` | - | - | - | - | **yes** |
| options `alter` | yes | yes | yes | yes | **absent** |
| options `useTraffic` | **true** | false | false | false | false |
| `altRoutes[].routeWaypoints` | yes | yes | yes | **absent** | yes |
| `altRoutes[].route_id` / `routing_id` | **yes** | no | no | no | no |
| `altitude.gain` / `.loss` | yes | yes | yes | **absent** | - |
| alternatives returned | 2 | 2 | 3 | 1 | 1 |

The boat request is 370 bytes against 381 for car/bike/walk, entirely because of the missing
`departure`. **Treat all of these as optional on both read and write** - a parser that requires
`routeWaypoints` or `altitude.gain` breaks on boat routes.

## 4. The coordinate + polyline codec (the core finding)

This is the piece the app can't do without: everything positional in both the request and the
response - waypoints, the drawn route, the overview - is one string format.

### Alphabet

**64 characters, deliberately shuffled** (this is why it does not look like base64):

```
0ABCD2EFGH4IJKLMN6OPQRST8UVWXYZ-1abcd3efgh5ijklmn7opqrst9uvwxyz.
 ^0                            ^31                            ^63
```

### Token stream

A geometry string is a stream of tokens. The **top two bits of the first character's index**
form a prefix code that gives both the token's length and its meaning:

| index of first char | flags | length | payload | value |
|---|---|---|---|---|
| 0-31 | `0x20` clear | **2 chars** | 11 bits | `payload - 1024` → delta, -1024..1023 |
| 32-47 | `0x20` set, `0x10` clear | **3 chars** | 16 bits | `payload - 32768` → delta, -32768..32767 |
| 48-63 | both set | **5 chars** | 28 bits | **absolute**, unsigned |

`payload` = big-endian base-64 over the token's characters, with the flag bits masked off the
first one (`&0x1F`, `&0x0F`, `&0x0F` respectively). Note the 2-char case needs no masking in
practice: index < 32 already, and `-1024` re-centres it.

Deltas are a **bias/excess-N** encoding, *not* two's complement - that detail cost real time to
find and gets the sign silently wrong if assumed.

### Values → coordinates

Tokens alternate **longitude, latitude, longitude, latitude, ...** Each accumulates against the
previous point of the same axis (an absolute token resets rather than adds):

```
lon = V * 360 / 2^28 - 180
lat = V * 180 / 2^28 -  90
```

Quantum: `360/2^28` ≈ 1.34e-6° ≈ **0.15 m** at the equator - lossy, but far below GPS noise.

### Decoder (reference, verified)

```python
A = "0ABCD2EFGH4IJKLMN6OPQRST8UVWXYZ-1abcd3efgh5ijklmn7opqrst9uvwxyz."
IDX = {c: i for i, c in enumerate(A)}

def tokens(s):
    i = 0
    while i < len(s):
        d0 = IDX[s[i]]
        if not (d0 & 32):                                     # 2 chars, small delta
            yield False, ((d0 << 6) | IDX[s[i+1]]) - 1024
            i += 2
        elif not (d0 & 16):                                   # 3 chars, big delta
            yield False, (((d0 & 15) << 12) | (IDX[s[i+1]] << 6) | IDX[s[i+2]]) - 32768
            i += 3
        else:                                                 # 5 chars, absolute
            yield True, (((d0 & 15) << 24) | (IDX[s[i+1]] << 18) |
                         (IDX[s[i+2]] << 12) | (IDX[s[i+3]] << 6) | IDX[s[i+4]])
            i += 5

def decode(s):
    pts, x, y, buf = [], 0, 0, []
    for isabs, v in tokens(s):
        buf.append((isabs, v))
        if len(buf) == 2:
            (ax, vx), (ay, vy) = buf
            x = vx if ax else x + vx
            y = vy if ay else y + vy
            pts.append((x * 360.0 / (1 << 28) - 180.0, y * 180.0 / (1 << 28) - 90.0))
            buf = []
    return pts

def encode_point(lon, lat):                 # a waypoint's `geometry` - always 10 chars
    def one(v):
        return "".join(A[i] for i in
                       [((v >> 24) & 15) | 48, (v >> 18) & 63,
                        (v >> 12) & 63, (v >> 6) & 63, v & 63])
    return one(round((lon + 180.0) * (1 << 28) / 360.0)) + \
           one(round((lat +  90.0) * (1 << 28) / 180.0))
```

A waypoint `geometry` is exactly this format with one absolute pair: **5 chars lon + 5 chars lat =
10 chars**, e.g. `9gzjpxXsXH` = 14.4069211, 50.0713981 (Pivnice Jamajka).

Every Czech longitude starts `9` and every latitude `x` simply because the leading character
carries only the top 4 value bits - one step is 22.5° of longitude / 11.25° of latitude, so the
whole country sits inside one.

## 5. Response shape

Common envelope: `status`, `statusMessage`, `planableCriterions`, `altRoutes[]` (one per
alternative), and for car also `routing_id` / `route_id` (uuid, presumably for follow-ups).

Per `altRoutes[]` entry:

- `totalTime` (seconds), `totalLength` (metres)
- `countryData[]` - per-country toll breakdown: `iso3`, `name`, `totalLength`, `payedLength`,
  `stickerTollLength`, `roadTollLength`, `specialTollLength`, `stickerTollEshopUrl`. Empty for PT.
- **`routes[]` - the waypoints echoed back**, each enriched with `name`, `description`,
  `multiTitle` (`["Pivnice Jamajka", "Staropramenná 458/23, Praha 5 - Smíchov, Česko"]`),
  `images` (`{"1x1": ..., "3x2": ...}` - the same templated sdn.cz URLs as the search photos,
  `{width}`/`{height}` placeholders and the pipe-separated `fl=` chain), `typeId`, `commerce`,
  and `mark {lat, lon}`. **The leg geometry hangs off the FIRST waypoint** as `routes[0].routes[]`.
- `altitude` - `data[]` of `{lon, lat, alt, niceAlt, dist}` plus `gain`, `loss`, `min`, `max`,
  `length`. Ready-made elevation profile; ~100 points for a long route. Note the coordinates here
  are float32-rounded.
- `popupIndex`, `popupMark [lon, lat]`, `popupAzimuth` - where to put the route's label.
- `routeWaypoints` - `"1;"` then a *coarse* overview polyline in the same codec (10 points for the
  377 km car route). Useful for a zoomed-out preview without decoding 4878 points.

### Car / walk leg (`routes[0].routes[].data`)

The complete key list, verified across the car/bike/walk captures - there is nothing else in there:

```
closures[]  geometry  id  length  pois[]  poisTitle  route_part_id  status  time  warnings[]
```

### Turn-by-turn instructions: OPT-IN via `itinerary: true` — SOLVED 2026-09-12

**This section previously concluded there were none.** That was correct for the captures it was
based on, but wrong as a statement about the API: turn-by-turn data is simply **not returned
unless you ask for it**. Options 1 and 2 below (derive maneuvers geometrically / mine street names
out of `.br4` tiles) are now **unnecessary** - do not build either.

The old option 3 guessed it was a *separate call*. It isn't. It is **one extra bool on the same
`tplanner` request**, so a route and its itinerary arrive together in a single round trip.

#### The request delta - exactly 11 bytes

`walk_fast.har` (381 B) vs `walk_fast_itinerary.har` (392 B) differ in one contiguous insertion,
with a 280-byte common prefix and a 65-byte common suffix:

```
without:  \x07  \x14tollExcludeCountries X\x00  \nuseTraffic \x10
with:     \x08  \x14tollExcludeCountries X\x00  \nuseTraffic \x10  \titinerary \x11
```

Two changes, both inside the options struct that the preceding `P` (`0x50`, FRPC struct tag)
opens:

1. the **member count** byte `0x07` -> `0x08`
2. a new member: name-length `0x09` + `itinerary` + value `0x11`

`0x11` is FRPC bool **true** - unambiguous here because `useTraffic` (`0x10` = false) sits
immediately before it and `alter` (`0x11` = true) immediately after. Omitting the member entirely
is the default (= no itinerary).

Confirmed across four captures - `walk_fast_itinerary` (criterion 131) and three car ones
(`car_route_plus_itinerary`, `car_itinerary_2`, `car_itinerary_3_marianskohorska`, all criterion
111). The user reports the web UI offers it for **car, walk and bike only - never for public
transport**, which is consistent: PT already carries its own far richer `items[]` leg list (see
below).

#### Where the data lands

Purely **additive** - a full key-path diff of the with/without pair shows nothing removed and
exactly one new array:

```
altRoutes[].routes[].routes[].data.routePoint[]
```

Recall the nesting (§ above): `altRoutes[0].routes[]` is the **waypoint** list, and every waypoint
except the last carries a nested `.routes[0].data` holding the leg *from* it. So `routePoint[]`
is **per leg**, alongside that leg's own `geometry`/`length`/`time`.

| field | type | meaning |
|---|---|---|
| `index` | int | **vertex index into that leg's own geometry**, 0-based |
| `commandType` | string | maneuver enum, see below |
| `commandText` | string | ready-made localized sentence incl. distance |
| `name` | string | street / way name (`""` when unnamed) |
| `color` | string | trail marking, e.g. `EducationTrail`; `""` when none. **Walk only** - the car capture has no `color` key at all |
| `nextDirection` | string | `""` in every sample so far - purpose unknown |

`index` being a geometry vertex index is confirmed by both captures: walk has 42 altitude points
and a max index of 41; car has 45 and 44. **Each leg indexes from 0 independently**, so a
multi-waypoint route must not be treated as one flat index space.

#### EVERY alternative carries its own itinerary

`altRoutes[]` is the alternatives list, and with `itinerary: true` **each alternative gets a
complete independent `routePoint[]`**. `car_itinerary_2` returned 3 alternatives (14/13/18 turns),
`car_itinerary_3_marianskohorska` returned 2 (12/12 - one via Mariánskohorská, one via the D1).
So one request yields every alternative's full turn list; switching the displayed alternative
needs no refetch. All alternatives echo the same `routeParams` (`criterion 111, departure true`) -
they are alternatives *of one mode*, not different modes.

#### Maneuver vocabulary (from 4 captures - still an OPEN SET)

| commandType | seen | example `commandText` |
|---|---|---|
| `TurnStraight` | 8 | `rovně` (always the `index 0` / "Start" entry) |
| `TurnLeft` | 22 | `odbočte vlevo směrem na Sokolská a pokračujte 120 m` |
| `TurnRight` | 18 | `odbočte vpravo směrem na naučnou stezku a pokračujte 85 m` |
| `TurnSlightlyLeft` | 2 | `mírně vlevo směrem na chodník a pokračujte 77 m` |
| `TurnSlightlyRight` | 10 | `mírně vpravo směrem na V Holešovičkách a pokračujte 1,6 km` |
| `TurnSharpRight` | 2 | `odbočte ostře vpravo směrem na V Olšinách a pokračujte 164 m` |
| `Roundabout` | 8 | `na kruhovém objezdu vyjeďte 2. výjezdem směrem na Bílovecká a pokračujte 280 m` |
| `HighwayExit` | 2 | `sjeďte na výjezdu 354 směrem na silnici I.třídy 11 a pokračujte 522 m` |
| `Exit` | 1 | `mírně vpravo směrem na silnici II.třídy 4785 a pokračujte 362 m` |
| `KeepLeft` | 2 | `držte se vlevo směrem na V Holešovičkách a pokračujte 2,4 km` |
| `KeepRight` | 1 | `držte se vpravo směrem na Nad Porubkou a pokračujte 397 m` |
| `Destination` | 7 | `dorazili jste do cíle` (always last) |

**`TurnSharpLeft` has still never appeared** (only its right-hand twin has) and is near-certain by
symmetry; U-turn and motorway-merge variants remain plausible and unconfirmed. Treat
`commandType` as an open set with a graceful fallback.

#### The roundabout exit number exists ONLY inside `commandText`

This is the single most consequential constraint for building our own turn banner. A full
key-set sweep over all 83 captured `routePoint` entries finds exactly **two** shapes:

```
walk:  [index, commandType, commandText, name, nextDirection, color]
car:   [index, commandType, commandText, name, nextDirection]
```

There is **no numeric exit-index field**. "vyjeďte **2. výjezdem**" and "na výjezdu **354**" are
plain text inside the Czech sentence. So composing our own localized instruction from
`commandType` + `name` + geometry distance would silently *lose the exit number* on every
roundabout and motorway exit - which is the one piece of information that makes those maneuvers
actionable. That argues strongly for rendering `commandText` verbatim and fixing the language at
the request level (`lang`, axis 3 of `PHONE-LOCALIZATION-PLAN.md`) rather than re-composing
locally.

`nextDirection` is `""` in **all 83** entries across every capture - purpose still unknown, safe
to ignore for now.

#### `commandText` is pre-rendered, and that has a consequence

`"odbočte vlevo směrem na Sokolská a pokračujte 120 m"` - the server already composes direction +
street + distance into one localized sentence. Cheapest possible turn banner: display it verbatim.

But it arrives in **the language of the request's `lang` field**, which every call site in
`MapRender.Shared` currently pins to `["cs","sk","en"]`. So an English UI would show Czech
instructions unless that ordering is changed - this is exactly axis 3 of
`PHONE-LOCALIZATION-PLAN.md`, and turn-by-turn is the first feature that makes it *visible* rather
than cosmetic. The alternative is to ignore `commandText` and compose our own sentence from
`commandType` + `name` + a distance computed from the geometry, which localizes properly but
throws away the server's phrasing.

#### `color` is a hiking feature, not decoration

`EducationTrail` (naučná stezka) appeared in the walk capture. For KČT-marked trails this field is
presumably where `Red`/`Blue`/`Green`/`Yellow` would surface - **unconfirmed**, needs one capture
of a route over a marked trail. For a hiking app that is the difference between "turn right" and
"turn right onto the red-marked trail", so it is worth capturing deliberately.

### Public transport leg - much richer

`data` has `departureISO`/`arrivalISO`, `startPos`/`endPos`, `startStopID`/`endStopID`,
`transferCount`, `agencies[]`, `payment[]`, `geometry` (the whole trip as one polyline), and
**`items[]`** - the individual legs.

#### `items[].type` - the leg kind (measured across both PT captures)

| `type` | meaning | has `geometry` | has `distance` | has `vehicleType` |
|---|---|---|---|---|
| **0** | **ride** a vehicle | yes | yes | yes |
| **1** | **walk** | yes | yes | no |
| **2** | **transfer / wait** at a stop | **no** | **no** | no |

Type 2 is a zero-geometry placeholder - it exists to show "change here" in the itinerary, and it
means **the leg polylines do not join up end to end**. Anything drawing the route should use
`data.geometry` (the whole trip in one string) rather than stitching `items[].geometry`.

#### `items[].vehicleType` (confirmed from real routes)

| value | mode | seen as |
|---|---|---|
| **1** | bus | `177` (`L177`, Prague city bus) |
| **2** | tram | `4`, `10`, `12`, `17` (day) and `93`, `98` (Prague night trams) |
| **4** | metro | `B` (`L992`), `C` (`L993`) |
| **7** | train | `R61 / Sp 1629`, `RJ 1018`, `Ex1 / EC 116`, `S1 / Os 3411` |

All four confirmed from `planroute_data/publictransitroute_multiple`. Values `3`, `5`, `6` remain
unseen (trolleybus / funicular / ferry are the obvious candidates).

`routeName` is display-ready and already carries the mix (`"R61 / Sp 1629"` = line / train number,
`"RJ 1018"` for RegioJet, `"C"` for metro, `"4"` for tram). `routeLongName` is the internal id
(`MS–R61`, `RJ_1018`, `L993`, `L10`). `vehicleName` is a named-train label when one exists
(`"Silesia"`). `agencyIndex` indexes `data.agencies[]`, e.g.
`["České dráhy, a.s.", "RegioJet", "PID"]`.

Ride legs also carry `startStopName`/`endStopName`, `startStopID`/`endStopID`, `tripID`, `routeID`,
`routePersistentID`, `direction` (`+1`/`-1`, the line's own direction index - not directly useful,
see below), `partDescription` (a `;;`-separated summary), and **`tripData[]`** - *every*
intermediate stop of the vehicle's whole run with `stopName`, `arrivalISO`, `departureISO`,
`stCodes[]`, and `in: true` marking only the stops actually ridden.

#### Boarding side: platform/track number, the tram/bus stand letter, and the real headsign

**Three separate fields, two of them easy to miss because they live at the STOP level
(`tripData[i]`), not the leg level:**

- **`startPlatform`/`endPlatform`** (leg-level) - populated for **trains** (`vehicleType 7`) as
  free text like `"3 / 2"` or `"- /  3"` (nástupiště / kolej - platform / track), and seen once
  for a **bus** (`vehicleType 1`, line 177) as a bare letter `"C"`. Null for every tram/metro leg.
- **`tripData[i].stCodes[]` with `id == 42`** (stop-level, per real station) - the **tram/bus stand
  letter**, exactly the "there's often an A, B, C stand" case. `startPlatform` being null for trams
  is NOT the same as "no stand data exists" - it just lives here instead. Verified: at Prague's
  Kobylisy, tram 10 boards from stand `'A'` while bus 177 boards from stand `'C'` **at the same
  named stop** - the whole reason this disambiguator exists. It is not always a bare letter either:
  at Želivského (a stop split across two streets) it resolves to a full location string
  (`'Vinohradská západ'`, `'ul. J.Želivského'`) instead of a letter. Read it off the `tripData`
  entry for the actual boarding stop, not off the leg. Absent (key missing, not just empty) at
  simple single-stand stops - most of them.
  - `id == 7` on the same `stCodes[]` array is a near-constant `'P'` (966 of ~990 occurrences) -
    despite looking similar, it is **not** a stand code. Whatever it flags (likely
    "wheelchair-accessible" or "has a real-time display"), it is not display-worthy positional
    information - don't confuse the two ids.
- **The real "směr ..." headsign is `tripData[-1].stopName`** - the *last* stop of the vehicle's
  whole run, not anything in the leg itself. Verified against real Prague signage: a captured tram
  12 leg boards at Anděl and alights at Strossmayerovo náměstí, but the vehicle's `tripData` runs
  all the way to **Lehovec** - which is the actual destination printed on tram 12's real front
  sign and the stop's platform display, not "Strossmayerovo náměstí" (where this rider happens to
  get off) and not derivable from the raw `direction` integer. Line 17 in the same trip likewise
  resolves to **Vozovna Kobylisy**, its real terminus.

So a boarding instruction should read **"nastupte směr `<tripData[-1].stopName>`, stanoviště
`<tripData[boardingIndex].stCodes[id==42].text>`"** when that code is present, with
`startPlatform` as a train/bus fallback when it is instead - never "direction 1", never the leg's
own `endStopName`.

Metro legs add `walkFromEntranceToPlatform` / `walkFromPlatformToExit` (seconds),
`undergroundGeometryIndex`, `metroOznStartID` / `metroOznEndID`.

#### Metro exits: no name/letter, but a real coordinate

Checked directly (11 metro-transfer captures, including one dedicated attempt - see below):
**there is no exit name or letter anywhere in a PT response** - nothing like "výstup A" /
"exit toward Bělehradská". A written exit label is not obtainable from this endpoint.

What IS there: the connecting `type == 1` walk item between a metro ride and the next leg
(surfacing to the street) carries a real **coordinate** for where you come up -
`oznEndCoord`/`oznStartCoord` on that item. So while there's no text label, the exact surfacing
point can still be shown as a pin/arrow on the map - genuinely useful, just not "Exit A" text.

`undergroundGeometryIndex` marks that item as the underground-transition segment;
`walkFromPlatformToPlatform` appears on a metro-to-metro transfer (stay underground),
`walkFromPlatformToExit` when the transfer instead surfaces to the street (bus/tram/on foot next).

**Caution: these walk-time fields look like fixed constants, not measured per-station
distances.** `walkFromPlatformToExit` was **exactly 105** at two entirely different stations
(Ládví/Florenc's trip and a separate I. P. Pavlova capture); `walkFromPlatformToPlatform` was
**exactly 150** across every one of 11 metro-to-metro transfer captures, regardless of station or
line pair. That is much more consistent with "the server pads every metro transfer by a generic
150s / exit by 105s" than with real walked-distance measurement. Treat them as a plausible time
allowance to add to the itinerary total, not as station-specific navigation data.

`metroexitsearch.har` (a 3-waypoint search - Vltavská → Nádraží Holešovice → Tusarova, with the
middle point chosen manually) is worth noting as a **negative result**: the server treated it as
two independent single-vehicle legs rather than one trip with an automatic transfer, so neither leg
carries any of the underground-transfer fields at all. A manually-chosen via-point does not exercise
this part of the protocol - only a normal two-waypoint search where the server itself inserts the
transfer does.

Walk legs carry `attributes[]` - per-edge OSM-ish tags (`length`, `time`, `pavement_status`,
`urban_area`, `fw`, `fc`, `oy`, `place_name`, `tourist_color`, `cycleway_name_color`,
`road_number`, ...).

#### `items[].info[]` - notices, and the live data

`id` is a message-type enum that decides which extra fields are present alongside `text`:

| `id` | extra fields | meaning |
|---|---|---|
| 14, 15, 20, 42, 45 | - | plain notice text |
| 123 | `info` | notice with a secondary string |
| 202, 203, 204 | `url` | disruption notice linking out (e.g. cd.cz výluka page) |
| **300, 302** | `delay`, `timestamp` | **live delay in seconds** |
| **304, 305** | `lat`, `lon`, `timestamp` | **live vehicle position** |
| 400 | `stopID` (+ `timestamp`) | stop-specific notice |
| 500 | `delay`, `stopID` | delay at a specific stop |

So real-time delays *and* live vehicle positions come free with the route response - no separate
subscription call in these captures.

#### Connection identity: `tripID`, and how it enables live refresh

Each `items[]` ride leg carries `tripID` (one specific real vehicle run), `routeID`/
`routePersistentID` (the line itself), and the whole trip carries `data.hash`. Verified stable:
the same real tram departure kept the identical `tripID` across three separate re-searches seconds
apart, while a *different* real run of the same line got a different `tripID`. So a chosen
itinerary's legs can be fingerprinted and later re-identified.

**No lightweight "refresh this trip's delay" endpoint was found.** `tripID` never appears in any
captured *request*, only in responses - `alterRoute` (a full re-plan) is the only endpoint seen.
That may just mean it hasn't been hit yet, not that it doesn't exist - worth a targeted capture if
this becomes a real feature (open a connection, wait, watch devtools for anything besides another
`alterRoute`).

Until/unless that surfaces, **re-planning is the refresh mechanism** - and the useful shape of it
is **per leg, not the whole remaining trip**. Each `items[]` entry already carries its own
`startStopID`/`endStopID`/`departureISO`, so a not-yet-boarded leg can be re-searched on its own:
same two stops, `criterion 200`, `datetime` = that leg's own *originally scheduled* departure
(a delayed real vehicle keeps its scheduled slot - only `info[]`'s `delay` moves), paging
`index = 0, 1, 2, …` up to some small cap while checking each result's `tripID` against the one
already known. This is the composition that avoids the "current position" problem a whole-trip
replan has: while still riding an earlier leg, there is no sensible single "from here" search that
answers "is the leg after next still on track" - each leg needs its own anchor.

This does double duty:

1. **Delay/position refresh**: `tripID` found again → pull the fresh `info[]` (ids 300/302/304/305
   - delay, live position) for that leg, nothing else changes.
2. **Missed-connection detection needs no extra logic**: `tripID` not found within the paging cap
   → treat identically whether the real cause is "genuinely replaced" or "delayed badly enough to
   fall out of the ranking" - either way the fix is the same: offer whatever the search returns
   instead. The absence itself is the signal, nothing needs to be inferred from delay arithmetic.

**Caveat**: this specific per-leg search-and-rematch composition is built from individually-proven
pieces (`tripID` stability, `index`-anchored paging, per-leg stop IDs) but has not itself been
captured as one HAR. Worth a quick manual check before relying on it: search a mid-journey leg's
own stop pair, on its own, at its scheduled time, and confirm the known `tripID` reappears.

### `payment[]`

`price`, `currency_type` (`"CZK"`), `type`, `stopFrom`, `stopTo`, `eshopName`, and optionally
`url` (carrier e-shop deep link) and `source {name, url}`.

**`price` is in CZK, not haléře**, and is a **float** - the 4-mode trip returns `801.5`, `32.5`,
`733`, `36`. `type` is `"price"` for the whole-journey total and `"partialprice"` for each
per-carrier segment; the segments sum to the total:

```
801.5 CZK price        Háj ve Slezsku -> Zborovská           (total)
 32.5 CZK partialprice Háj ve Slezsku -> Ostrava-Svinov      ODIS
  733 CZK partialprice Ostrava-Svinov -> Praha hl. n.        (RegioJet)
   36 CZK partialprice Hlavní nádraží -> Zborovská           Pražská integrovaná doprava
```

## Validation

What was actually checked, not assumed:

- **All 17 absolute codes** found across the three responses decode to their own `mark` /
  `startPos` / `oznStartCoord` to **within 0.05 m**, and **re-encode byte-identically** (so the
  encoder is proven too, which is what the request needs).
- **Walk route**: decodes to 8 points; the response's own 8 `altitude` samples match point for
  point. Decoded length **364 m** vs stated **364 m**.
- **Car route**: 4878 and 5030 points across the two alternatives; **377,405 m vs 377,691 m** and
  **349,513 m vs 349,810 m** stated (99.9%).
- **Public transport**: 3982 points, **364,658 m vs 362,993 m** (100.5%).
- **`routeWaypoints`** decodes to 10 clean waypoints marching Opava → Prague.
- Every decoded route's bounding box lies inside Czechia.
- **The HAR's 4-mode trip**: whole-trip geometry decodes to 3974 points, **364,725 m vs 362,983 m**
  stated. Each leg decodes to a sane point count for its length (168 pts / 14 km regional train,
  3659 pts / 345 km RegioJet, 29 pts / 985 m metro, 54 pts / 1860 m tram).
- **`items[].distance` sums to exactly `totalLength`**: 718 + 13991 + 345089 + 211 + 985 + 2 +
  1860 + 127 = **362,983** = `data.length` = `altRoutes[0].totalLength`. Exact, to the metre - a
  free consistency check for any implementation.
- **The request round-trips**: the HAR body is 426 bytes and decodes cleanly as FRPC
  `alterRoute`, matching `Content-Length` exactly. The four mode HARs likewise decode cleanly at
  381 / 381 / 381 / 370 bytes (car / bike / walk / boat).
- **Four more modes, eight more routes**: every geometry in the car/bike/walk/boat HARs decodes to
  within **100.0-100.1%** of its stated length (11,055 vs 11,051 m; 13,690 vs 13,691; 13,947 vs
  13,945; 11,074 vs 11,067; 13,075 vs 13,072; 9,654 vs 9,655; 10,494 vs 10,486; 7,783 vs 7,776),
  with **0** absolute-code round-trip mismatches. The codec is now exercised across five transport
  modes and route lengths from 364 m to 377 km.

The sub-0.5% length gaps are my flat-earth `111320 m/deg` check, not the codec.

## Capture quality (why the HAR matters)

The plain-text `searchroute_*.txt` request captures are **damaged**: the copy stripped every
control byte, so the FRPC magic `CA 11 02 01` survives only as a bare `CA`, and e.g. the walk
`criterion` value byte `0x84` is gone entirely (recovered here from the response echo instead).
Field names and nesting were still readable, but the framing bytes were not verifiable.

**The HAR does not have this problem.** Its `postData.text` is the body mojibake'd through
latin-1 → UTF-8, which is *lossless* and exactly reversible:

```python
body = har_entry["request"]["postData"]["text"].encode("utf-8").decode("utf-8").encode("latin-1")
# 432 UTF-8 bytes -> 426 original bytes, matching Content-Length
```

(The response is even easier - HAR stores it with `"encoding": "base64"`.)

**So: HAR is the capture format to use for anything else that needs verifying.** Still outstanding,
and each needs exactly one HAR:

- a **bus** leg, to fill in the remaining `vehicleType`
- a **bike** route, to confirm which of 121-125 is which
- a car route with `alter` flipped, to prove it controls alternatives

Byte-diffing a *rebuilt* request against the capture (the way `PoiPhotoBatchProtocol` was verified)
is still worth doing as the first implementation step, but it is now a straightforward check rather
than a blocked one - the reference bytes exist.

## Decimating the polyline for display

The returned geometry is full-detail - fine down to house-level zoom, which is far more than the
screen ever needs. Real numbers from the captures:

| route | points | string |
|---|---|---|
| car, 377 km | **4878** | 20,626 chars |
| public transport, 363 km | **3974** (3779 after dedupe) | 17,316 chars |
| walk, 364 m | 8 | 39 chars |

### The spacing is curvature-adaptive - don't judge it by the median

A median segment of ~61 m (car) / ~50 m (PT) looks far too coarse to trace a road accurately. It
isn't: the encoder puts points where the road bends and almost none where it doesn't, so the median
is just an average over a route that is mostly motorway.

Full distribution, **car**: min **3.85** / p5 16.8 / p25 42.6 / **p50 61.0** / p75 87.5 / p90 134 /
p95 193 / p99 363 / max **1658 m** (mean 77.4).
**Public transport**: min **0.67** / p5 21.0 / p25 34.4 / **p50 50.5** / p75 110 / p90 221 /
p95 324 / p99 567 / max **2102 m** (mean 96.5).

Segment length bucketed by the turn angle at the vertex (car route) shows the adaptivity directly:

| turn at vertex | count | median segment | mean |
|---|---|---|---|
| 0-0.5° (straight) | 806 | **80.0 m** | 117.9 m |
| 0.5-2° | 2480 | 70.6 m | 83.7 m |
| 2-5° | 1296 | 48.6 m | 52.4 m |
| 5-15° | 243 | **16.8 m** | 20.0 m |
| 15-45° | 31 | **11.0 m** | 20.5 m |
| 45-180° | 20 | 41.3 m | 69.0 m |

A 1658 m segment on a straight motorway is not lost precision - a straight needs two points. In
real curves the spacing tightens to 11-17 m.

**How closely does it actually trace the road?** Deviation between the drawn chord and the implied
arc: **median 0.19 m, p95 0.59 m, p99 1.45 m**. One screen pixel at this latitude is ~0.45 m at z18
and ~1.8 m at z16, so p95 is about **1.3 px at z18** and **0.3 px at z16** - visually exact, which
is what mapy.cz itself shows.

(That same measurement reports a 102 m max, which is an artifact of inferring a radius from the
turn angle: at a genuine sharp corner - a junction or hairpin - there is no arc to approximate. The
~20 vertices turning 45-180° are corners the encoder represents *exactly*, with a vertex on the
corner itself.)

This also explains the decimation numbers below: because the source is already curvature-adaptive,
RDP mostly removes redundant straight-line vertices, so the curve detail survives even at 1.9%
retention.

### How much is actually needed, per zoom

Ramer-Douglas-Peucker at a **1-screen-pixel** tolerance, car route, whole line:

| zoom | z8 | z10 | z12 | z14 | z16 | z18 |
|---|---|---|---|---|---|---|
| points kept | 92 | 234 | 527 | 1100 | 2293 | 3942 |
| % of 4878 | 1.9% | 4.8% | 10.8% | 22.6% | 47.0% | 80.8% |

Read that the right way round: the density is *justified* at z18 and 50x wasted at z8.

### Culling and decimation together bound it to ~100 points

The zoom where you need the most points is also the zoom where almost none of the route is on
screen. Combining a viewport cull with the 1px decimation, on a 480x800 screen centred mid-route:

| zoom | points in viewport | after 1px decimation |
|---|---|---|
| z8 | 3224 / 4878 | **56** |
| z10 | 630 | **26** |
| z12 | 191 | **22** |
| z14 | 39 | **10** |
| z16 | 15 | **9** |
| z18 | 4 | **2** |

**Worst case across every zoom is under ~100 points on screen** (z8's 56 here; ~92 if the whole
route is framed exactly). So this is not a "how do we cope with 4878 points" problem once both
steps are in - it is comfortably cheap. Cull first (it is O(n) and throws away the most), then
decimate what survives.

Keep the last point *outside* the viewport on each side, or lines will visibly detach from the
screen edge instead of running off it.

### Do the expensive part once: an importance ranking

Do **not** re-run RDP on every zoom change. Instead rank each vertex once, at load, by *the RDP
error at which it first becomes necessary*, measured in **normalised mercator units** (so it is
zoom-independent). Drawing is then a single O(n) pass: keep vertex `i` when
`importance[i] > tolerance`, where `tolerance = 1 / (tileSize << zoom)` for a 1px budget (divide
by the app's tile render scale, since `TileSize` here is 384 at 1.0x - see PHONE-TILE-SCALE-PLAN.md).

**This is exactly equivalent to re-running RDP, not an approximation** - verified against the car
route at z8/z10/z12/z14/z16/z18, **0 vertices differ at any zoom**. The equivalence depends on one
detail: when recording a vertex's error, **clamp it to its parent's** (`min(error, parentError)`)
so the ranking is monotone down the recursion. Without that clamp a child can out-rank its parent,
the filter admits a point whose context was dropped, and the results diverge from real RDP.

Rotation costs nothing here - it preserves distances, so the ranking stays valid.

### Trap: the public-transport geometry contains duplicate points

The 4-mode PT route has **195 exact duplicate consecutive points out of 3974** (~5%); the car route
has **0**. They are zero-length segments, and naive perpendicular-distance code divides by zero on
them. **Dedupe consecutive identical points before ranking** - it is also a free ~5% saving.

### Tolerance

1px is a reasonable default and needs no tuning given the numbers above. If a coarser line is ever
wanted, at z16 the whole-route counts are 0.5px → 3164, 1px → 2293, 2px → 1566, 4px → 1100,
8px → 764. Below ~2px the differences are invisible on a 4.5" screen.

## Notes for implementing this on the phone

- `tplanner` is on `mapy.com`, which the app already reaches - **not** `vectmap.mapy.cz`, the host
  WP8.1 cannot TLS-negotiate with. No new connectivity risk.
- FRPC encode/decode already exists (`MapRender.Shared/Frpc`, `FrpcWriter.BuildCall`), so only the
  coordinate codec is new code. It is small, pure, and trivially unit-testable against the numbers
  in "Validation" above - the same shape as `LabelCandidateCodec`'s round-trip test.
- The photo URLs in the response carry the **same `fl=rot,...%7Cres,...` pipe problem** already
  hit and solved in the search work: the CDN 400s on a combined rotate+resize, so strip the `rot`
  flag and apply it as a client-side `RotateTransform`.
- 4878 points for a 377 km route is far more than a phone screen needs - see "Decimating the
  polyline for display" above for the measured numbers and the recommended
  rank-once/filter-per-frame approach. `routeWaypoints` is a ready-made coarse version (10 points
  for that route) if a zoomed-out preview is wanted before the full geometry is even decoded.
- For public transport, draw `data.geometry` (one polyline for the whole trip), **not** the
  per-leg `items[].geometry` - the type-2 transfer legs have no geometry, so per-leg stitching
  leaves gaps. Use `items[]` for the *itinerary list*, `data.geometry` for the *line on the map*.
- A PT `tripData[]` can be long (49 stops for one leg here, 102 across the trip) and most of it is
  not ridden - filter on `in: true` unless building a full stop-by-stop timetable view.
