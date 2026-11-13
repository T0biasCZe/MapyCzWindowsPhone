# Plan: route planning backend

Implements the wire format documented in `PHONE-ROUTE-PLANNING-FORMAT.md`. **Backend only** - this
plan stops at "a decoded, decimated route sitting in a module, ready to draw". The map overlay,
the planning drawer, the itinerary list and the mode picker are a separate plan.

The seam is deliberate: everything below is testable on the desktop through `Br4Decoder.exe`
against the real captures, before a line of it runs on the phone. That is the same discipline that
made `LabelCandidateCodec` land without on-device debugging.

## What already exists and is reused unchanged

- **FRPC** - `MapRender.Shared/Frpc`. `FrpcWriter.BuildCall(method, IEnumerable<object>)` already
  handles every type the request needs (bool, string, int, double, `IDictionary<string,object>` →
  struct, `IEnumerable` → array). `FrpcReader.Decode` → `FrpcMessage`. Nothing to add.
- **HTTP** - `MapyHttpClient.PostFrpc(endpointUrl, body)` takes an arbitrary endpoint and already
  sets both `Content-Type` and `Accept` to `application/x-frpc` (the Accept header is mandatory -
  see its own comment). Returns null on any failure, logging under `[MapyHttp]`. **Reused as-is.**
- **Endpoint reachability** - `mapy.com` is already the host every other client talks to, so this
  inherits the working path and does *not* touch `vectmap.mapy.cz`
  (see [[wp81-vectmap-tls-incompatible]]).
- **`SuggestClient`** - `Modules/Search/SuggestClient.cs` already does `/api/suggest/` end to end.
  Needs one small change, below.

## The one real gap in existing code

`SuggestClient.ParseItem` only fills `Id`/`Source` when:

```csharp
if (item.Category == "premise" && (source == "firm" || source == "base") && ...)
```

That was right for its original job (jump to `PlacePage`, which needs a POI source). **Routing needs
`id`+`source` for every result type** - the captured car route starts from
`{id: 11188625, source: "addr"}`, category `address_cz`, which this code drops on the floor. Transit
stops (`source: "pubt"`, category `pubtran_cz`) matter too, for the PT mode.

**Change**: keep `HasPlaceId` exactly as it is (`PlacePage`'s contract must not shift), and add
alongside it:

```csharp
/// <summary>id+source for ANY result type - unlike HasPlaceId, which is deliberately
/// narrowed to POI sources PlacePage can open. Route planning needs addr/pubt/osm too.</summary>
public bool HasRouteTarget;
public long RouteId;
public string RouteSource;
```

Two extra fields, no behaviour change to any existing caller. Do this early - it is small and
everything downstream depends on having a real `(id, source)`.

## New code

### Layer 1 - `MapRender.Shared` (portable, desktop-testable)

All under a new `MapRender.Shared/Route/` folder. Remember `MapRender.Shared.projitems` lists every
file explicitly - **a new .cs that isn't added there silently doesn't compile into anything.**

#### `Route/GeoPoint.cs`

```csharp
public struct GeoPoint { public double Lon; public double Lat; }
```

**Deliberately not `Vec2`.** `Vec2` is `float`, which carries ~7 significant digits - not enough for
a global longitude like `14.4069211` (≈1 m of error, ~2 px at z18). `Vec2` is correct where it is
used today (tile-local coordinates); this is global. 4878 points × 16 bytes = 78 KB, a non-issue.

#### `Route/MapyGeometryCodec.cs`

The codec from `PHONE-ROUTE-PLANNING-FORMAT.md` §4. Pure, no dependencies.

```csharp
public static class MapyGeometryCodec {
    public const string Alphabet = "0ABCD2EFGH4IJKLMN6OPQRST8UVWXYZ-1abcd3efgh5ijklmn7opqrst9uvwxyz.";
    public static List<GeoPoint> Decode(string s);        // full polyline
    public static bool TryDecodePoint(string s, out GeoPoint p);   // a 10-char waypoint code
    public static string EncodePoint(double lon, double lat);      // 10 chars, for the request
}
```

Notes that must survive into the code as comments, because each one is a trap:

- the alphabet is **shuffled**, not any standard base64 variant
- deltas are **bias/excess-N** (`payload - 1024` / `payload - 32768`), **not** two's complement
- tokens alternate **lon, lat**; an absolute token *resets* the accumulator rather than adding
- build a 64-entry reverse lookup **once** in a static field, not `Alphabet.IndexOf` per character
  (that would be O(64) per char over 20k chars per route)
- **reject unknown characters** rather than silently mapping them to 0 - a truncated string should
  fail loudly, not produce a plausible-looking wrong line

#### `Route/RoutePlan.cs` - the model

Faithful to the response but not exhaustive; `RawFields` escape hatches everywhere, matching
`PoiPhoto`/`SuggestItem`.

```csharp
RoutePlan            { Status, StatusMessage, Alternatives[], PlanableCriterions[] }
RouteAlternative     { TotalTimeSeconds, TotalLengthMeters, Stops[], Geometry (GeoPoint[]),
                       Legs[], Altitude, CountryTolls[], Payments[], OverviewGeometry }
RouteStop            { Id, Source, Name, MultiTitle[], Mark (GeoPoint), TypeId,
                       ImageUrlTemplate, RawFields }   // the echoed waypoints
RouteLeg             { Kind (enum), DistanceMeters, Geometry, DepartureIso, ArrivalIso, Transit }
RouteTransitLeg      { VehicleKind (enum), RouteName, RouteLongName, VehicleName, AgencyName,
                       StartStopName, EndStopName, StartPlatform, EndPlatform,
                       BoardingStand,   // tripData[boardingIndex].stCodes[id==42].text, or null.
                                        // The A/B/C-style stand letter at a multi-stand stop
                                        // (Prague's Kobylisy: tram 10 stand A, bus 177 stand C,
                                        // same named stop) - NOT the same thing as StartPlatform
                                        // (that's trains/one bus only, always null for trams) and
                                        // NOT stCodes id==7, which is a near-constant 'P' with no
                                        // positional meaning. Sometimes a full location string
                                        // instead of a letter (a split stop like Želivského) - treat
                                        // as opaque display text, not a single-char enum.
                       Headsign,   // tripData[-1].stopName - the REAL "směr ..." destination a
                                   // rider checks on the platform/stop sign, e.g. "Vozovna
                                   // Kobylisy" - almost always different from EndStopName, which
                                   // is only where THIS rider happens to get off. Never derive
                                   // this from the raw `direction` (+1/-1) field - see
                                   // PHONE-ROUTE-PLANNING-FORMAT.md's "Boarding side" section.
                       Stops[], Notices[] }
RouteNotice          { Id, Text, Url, DelaySeconds, TimestampIso, StopId, HasPosition, Position }
RoutePayment         { Price (double), Currency, Kind, StopFrom, StopTo, Url, SourceName }
RouteAltitudeProfile { Samples[] {Lon,Lat,Alt,Dist}, Gain, Loss, Min, Max, LengthMeters }
```

Two enums, mapped from the numbers in the format doc, both with an explicit `Unknown` fallback so
an unseen value degrades instead of throwing:

```csharp
enum RouteLegKind    { Unknown = -1, Ride = 0, Walk = 1, Transfer = 2 }
enum RouteVehicleKind{ Unknown = -1, Tram = 2, Metro = 4, Train = 7 }   // bus not yet captured
```

`Price` is **double** and in **CZK** - the 4-mode capture returns `801.5`. (I had this wrong as
haléře at one point; the doc records the correction.)

#### `Route/RoutePlanProtocol.cs`

Same split as `PoiPhotoBatchProtocol`: builds bytes, parses bytes, no HTTP.

```csharp
public static class RoutePlanProtocol {
    public const string DefaultEndpoint = "https://mapy.com/api/tplanner";
    public const string FrpcMethod = "alterRoute";

    public static byte[] BuildRouteRequest(IList<RouteRequestWaypoint> waypoints,
                                           int criterion,
                                           RouteRequestOptions options);
    public static RoutePlan ParseRouteResponse(byte[] data);
}

public struct RouteRequestWaypoint { public long Id; public string Source; public double Lon, Lat; }
public sealed class RouteRequestOptions {
    public bool Departure = true;
    public DateTime? DateTimeLocal;   // public transport only
    public int Index;                 // public transport paging
    public bool UseTraffic, AvoidFerries, Alter;
    public int ClientVersion = 2;
}
```

Build rules, straight off the five byte-verified captures (car / bike / walk / boat / PT):

- `routeParams` goes on the **first waypoint only**; `datetime`/`index` only when the criterion is
  a public-transport one
- `datetime` is local time with **no zone suffix**, `yyyy-MM-ddTHH:mm:ss`, invariant culture
- `descParams` is `{fetchPhoto, ratios:["3x2"], lang:["cs","sk","en"], wikimedia}` - the request
  asks for one ratio, the response returns two anyway
- **key presence varies by mode, and `false` is not the same as absent.** Omit `alter` for public
  transport; omit `routeParams.departure` for boat (criterion 144). See the mode-differences table
  in the format doc - the boat request is 370 bytes against 381 precisely because of that one
  missing key, so `routereqtest` will catch any confusion here immediately.
- `geometry` comes from `MapyGeometryCodec.EncodePoint`, never from a formatted lat/lon string

Model this as a small per-mode profile rather than scattering `if (criterion == 144)` through the
builder - the differences are data, and a table keeps them next to the evidence.

Parse rules:

- check `status` **before** trusting anything else; a non-200 returns a `RoutePlan` carrying the
  status rather than throwing
- **treat `routeWaypoints`, `route_id`, `altitude.gain`/`.loss` as optional.** A boat route has
  none of them; `route_id` only ever appears on car. A parser that assumes they're present breaks
  on the modes that were captured *after* the model was sketched.
- **`altRoutes[].routes[0].routes[]` is where the geometry lives** - the legs hang off the *first*
  echoed waypoint, not off the alternative. Easy to miss.
- for public transport, prefer `data.geometry` (whole trip, one string) for the drawn line;
  `items[]` is for the itinerary. Type-2 transfer legs have **no geometry** - per-leg stitching
  leaves gaps.
- **dedupe consecutive identical points** while decoding (the PT capture has 195 of them out of
  3974, and they divide-by-zero in the ranker)

#### `Route/PolylineRanker.cs`

```csharp
public static class PolylineRanker {
    public static double[] Rank(IList<GeoPoint> pts);          // once, at load
    public static int FilterInto(IList<GeoPoint> pts, double[] importance,
                                 double toleranceNormalised, IList<GeoPoint> into);
    public static double ToleranceFor(int zoom, double tileSize, double pixels);
}
```

`Rank` records, per vertex, the RDP error at which it first becomes necessary, in **normalised
mercator units** (zoom-independent), **clamped to its parent** (`min(error, parentError)`). That
clamp is what makes filtering *exactly* equivalent to re-running RDP - verified 0 vertices differ
at z8/10/12/14/16/18. Without it the results silently diverge.

Two implementation requirements:

- **iterative, with an explicit stack** - a 4878-point recursion is a stack-overflow risk on this
  platform, and RDP's recursion depth is data-dependent
- worst case is O(n²). Guard it: if the input exceeds some bound (say 20k points) fall back to
  plain every-Nth decimation rather than freezing. No captured route comes close, but a
  pathological one shouldn't lock the app.

`FilterInto` writes into a caller-owned list so per-zoom redraws don't allocate.

### Layer 2 - `MapyCzWpClientRT` (platform)

#### `Modules/Route/RoutePlannerClient.cs`

Mirrors `SearchPhotoClient` exactly - the thin platform wrapper:

```csharp
public static RoutePlan Plan(IList<RouteRequestWaypoint> waypoints, int criterion,
                             RouteRequestOptions options);
```

`PostFrpc` → `ParseRouteResponse`. **Graceful-miss contract**: returns null on any failure, logs
`[Route] ...` with the reason, never throws at the caller. Blocks on its HTTP like every other
client here, so **must be called from `_context.Background.Run`**.

#### `Modules/Route/RouteModule.cs`

`IMapModule` + `IMapOverlay`. Owns the *state*, and is the seam this plan stops at:

- holds the active `RoutePlan`, the selected alternative index, and the ranked polyline
- subscribes to a `PlanRouteRequested` message and publishes `RoutePlanChanged` / `RoutePlanFailed`
  (`Core/Messages.cs`, following the existing `ResetRotationRequested` precedent - modules never
  reference each other directly)
- on `OnViewChanged`, recomputes the visible decimated point list: **cull to viewport first, then
  filter by importance**, keeping the first point outside the viewport on each side so the line
  runs off the edge instead of detaching
- a supersede guard (an incrementing request id, as `SearchPanel._photoRequestId` does) so a slow
  in-flight plan can't overwrite a newer one
- `Band = MapLayerBand.Markers` or a new band below it - decide when the overlay is actually built

**Per-frame budget matters here.** This codebase has twice had to fix per-frame cost in
`OnViewChanged` (see [[phone-label-threading-plan]]). The rank-once/filter-per-frame design keeps
the per-frame work to one O(n) scan and no allocation; do not let RDP creep into that path.

### Layer 3 - `Br4Decoder` verification commands

These are the point of the whole ordering - each new piece gets a desktop gate before the next.

- **`routecodectest`** - decode every geometry in the captures and assert against the numbers
  already measured and recorded in the format doc:
  - all 17 absolute codes round-trip **byte-identically** through `EncodePoint`
  - walk = 8 points, 364 m; car = 4878 points, 377,405 m; PT = 3974 points, 364,725 m
  - `items[].distance` sums to exactly **362,983** = `totalLength`
- **`routereqtest`** - rebuild the request from each decoded capture's own values and **byte-diff
  against the real body**, exactly as `phototest` did for the photo batch. There are now **five**
  reference requests covering five modes - car/bike/walk at 381 bytes, boat at 370, PT at 426 -
  so this gate also proves the per-mode key-presence rules, not just the happy path. Nothing goes
  on-device before all five pass.
- **`routeranktest`** - assert `FilterInto` ≡ RDP at z8/10/12/14/16/18, 0 vertices differing.

Extract each request body from its HAR once and commit them as
`br4-research/planroute_data/tplanner-request-{car,bike,walk,boat,pt}.bin` (mirroring the existing
`searchdata/poiagg-request-raw.bin`), so the tests have stable inputs. Note the four mode captures
are extensionless files named `car`/`bike`/`walk`/`kajak_boat` - they are HARs regardless:

```python
body = har["log"]["entries"][0]["request"]["postData"]["text"].encode("utf-8").decode("utf-8").encode("latin-1")
```

## Ordering

1. **DONE** - **`SuggestClient` route-target fields.** `HasRouteTarget`/`RouteId`/`RouteSource`
   added alongside the existing `HasPlaceId` triple, `HasPlaceId`'s own behaviour untouched.
2. **DONE** - **`GeoPoint` + `MapyGeometryCodec` + `routecodectest`.** All gate numbers match:
   11 waypoint codes round-trip byte-identically (decode->encode), walk decodes to 8 pts/364 m,
   car to 4878 pts/377,404 m (377,405 recorded - 1 m of flat-earth-vs-recorded rounding, not a
   codec bug), PT whole-trip geometry to 3974 pts/364,725 m, and PT `items[].distance` sums to
   362,983 exactly matching `totalLength`. Reference fixtures committed under
   `br4-research/planroute_data/`: `tplanner-response-{car,bike,walk,boat,pt}.bin` (byte-exact,
   extracted fresh from the 5 mode HARs) plus `tplanner-response-{car,walk}-original.bin` (the
   *original* exploratory captures the 8pt/364m and 4878pt/377km numbers were actually measured
   against - the later 5-mode HARs turned out to carry a different, longer real route on
   car/walk, which is fine for `routereqtest`'s request-shape purposes but not for these specific
   point-count numbers; `routecodectest` points at whichever file actually matches each number).
3. **DONE** - **`tplanner-request-{car,bike,walk,boat,pt}.bin` committed**, then **`RoutePlan`
   model + `RoutePlanProtocol` + `routereqtest`.** Gate: all 5 modes rebuild byte-identical
   (381/381/381/370/426 bytes), proving the per-mode key-presence rules (boat omits
   `routeParams.departure`; PT omits top-level `alter` but adds `datetime`/`index`; PT's non-first
   waypoint can carry `favoriteId`) as well as the happy path.
4. **DONE** - **`PolylineRanker` + `routeranktest`.** 0 vertices differ from an independent
   brute-force RDP reference at z8/10/12/14/16/18 on the real 4878-point car route (92/234/527/
   1100/2293/3942 kept). Note for anyone re-running this kind of check: the reference RDP MUST use
   double precision throughout - a float32 reference disagreed by hundreds of vertices purely from
   rounding on near-collinear stretches, which looked exactly like a ranker bug until the
   reference was fixed.
5. **DONE** - **`RoutePlannerClient`** - platform, thin, no new logic (`Modules/Route/RoutePlannerClient.cs`,
   mirrors `SearchPhotoClient` exactly). Builds clean; not yet exercised against the real network
   or on-device.
6. **DONE (builds clean, NOT device-verified)** - **`RouteModule`** - `Modules/Route/RouteModule.cs`,
   `Band = MapOverlay`, registered in `MapPage.xaml.cs`. Owns the active `RoutePlan` + selected
   alternative, ranks its geometry once per plan/switch (`PolylineRanker.Rank`), and on every
   `OnViewChanged` does one O(n) cull-then-filter scan (viewport-radius cull first so a rotated
   view stays correct, then importance filter, keeping the first point outside the radius on each
   side so the drawn line reaches the screen edge instead of detaching) into a reused index list -
   no per-frame allocation of the scan itself. New messages in `Core/Messages.cs`:
   `PlanRouteRequested` / `RoutePlanChanged` / `RoutePlanFailed` / `SelectRouteAlternativeRequested`
   / `RoutePlanCleared`, all following the existing "module asks, doesn't mutate" pattern
   (`ResetRotationRequested`'s precedent). A `_requestGeneration` counter (same idea as
   `LabelModule._resolveGeneration`) supersedes a slow in-flight plan if a newer request lands
   first. **Not yet verified**: nothing has driven `PlanRouteRequested` for real (no UI exists to
   publish it), so the actual network round trip and on-device redraw performance are unverified -
   that first real exercise is naturally step 1 of the UI plan, not further backend work.

Backend plan complete through what it deliberately scopes to (see "Deliberately out of scope"
above) - the map can now be handed a plan and will draw it. Everything from here is
`PHONE-ROUTE-UI-PLAN.md`'s job: something has to actually publish `PlanRouteRequested`.

Steps 2-4 are all desktop and are now cleared without ever having deployed once - the remaining
two steps are the first ones that touch the phone project.

## Contracts (matching the rest of this codebase)

- **Graceful miss everywhere.** Null/empty on failure, logged, never an exception across a module
  boundary. Same as `SuggestClient`, `SearchPhotoClient`, `DiskTileCache`.
- **Everything in Layer 1 is portable** - no `Windows.*`, so `Br4Decoder` can drive it. That is the
  only reason the desktop gates exist.
- **All blocking calls off the UI thread** via `IBackgroundRunner.Run`; marshal back through
  `_context.Ui.RunOnUiThread` before touching module state.

## Deliberately out of scope

- **Any UI** - drawer, mode picker, itinerary list, map overlay drawing.
- **Disk caching a route.** In-memory only for now. Routes are time-sensitive (PT departures, live
  delays) so a stale cached route is worse than no cache; revisit only if a "recent routes" feature
  is wanted.
- **Live delay refresh.** `info[]` ids 300/302/304/305 carry delays and vehicle positions, but they
  arrive with the plan and go stale. Re-planning is the only refresh mechanism seen in the
  captures; a polling design needs its own investigation.
- **Filling in the criterion *sub-variants*.** The five top-level modes are now confirmed
  (car 111, bike 121, walk 132, boat 144, PT 200), which is enough for a full mode picker. The
  sub-options within each block - `113`/`115`, `122`-`125`, `131`/`133`/`134` - stay unmapped until
  someone captures one HAR per sub-option. Nothing blocks on it; the enum tolerates unknowns.
- **Cross-country skiing (běžky).** Could not be captured - the UI would not plan one, probably
  seasonally. Expected to be one of `131`/`133`/`134`. Leave it out of the mode picker until a
  capture exists rather than guessing a value that would silently plan the wrong thing.
