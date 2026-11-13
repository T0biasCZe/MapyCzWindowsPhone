# POI detail/photos/weather/bestaround - reverse-engineered

Captures in this folder: `fountain_request/response.txt` (a plain point POI, source `base`),
`store_request/response.txt` (a business, source `firm`), `store_photosrequest.txt` (extra photo
gallery), `bestaround.txt`, `forecast.txt`. Decoder used: `frpc_decode.pl` in this folder (generic
FRPC binary walker - `perl frpc_decode.pl <file> [--b64]`).

## Capture format gotcha

The `*_request.txt`/`*_response.txt` files are NOT clean binary - whatever tool produced them
mangled the raw bytes twice:

1. **Latin-1 -> UTF-8 mojibake.** Every raw byte 0x80-0xFF got expanded into its 2-byte UTF-8
   encoding (e.g. real byte `0xCA` became `0xC3 0x8A`). Fix: `iconv -f UTF-8 -t ISO-8859-1`.
2. **Bare LF -> CRLF.** Every real `0x0A` byte in the binary (which FRPC's length-prefixed
   encoding produces plenty of, coincidentally) got turned into `0x0D 0x0A`. Fix: collapse every
   `\x0d\x0a` back to a single `\x0a`.

After both fixes the request bodies match their own `Content-Length` header exactly (95 bytes for
`fountain_request.txt`, ~103 for `store_request.txt` modulo a stray leading byte from where the
header/body split was cut). The `*_response.txt` files are plain base64 of the same binary FRPC
framing - no mojibake there since base64 is pure ASCII - `frpc_decode.pl foo.txt --b64`.

## The `detail` call

Same endpoint, magic bytes, and `FrpcWriter`/`FrpcReader` machinery this repo already has for
`lookupbox` (`MapRender.Shared/Poi/PoiAggProtocol.cs`) - just a different FRPC method name:

```
POST https://mapy.com/api/poiagg
Content-Type / Accept: application/x-frpc

detail(idType: string, id: int, options: struct)
```

Decoded real calls:

```
detail("base", 2325474, {fetchPhoto: true, ratios: ["default","1x1","16x9"], wikimedia: true, lang: ["cs","sk","en"]})
detail("firm", 13315474, {fetchPhoto: true, ratios: ["default","1x1","16x9"], wikimedia: true, lang: ["cs","sk","en"], query: ""})
```

- **`idType`** is `"base"` for a plain point POI, `"firm"` for a business - and **this is exactly
  the same string `PoiMarker.Source` already carries** from the `lookupbox` response
  (`MapRender.Shared/Poi/PoiMarker.cs`, field doc comment currently says "e.g. `osm`" - it's
  really the id-namespace, and `base`/`firm` are two more real values for it alongside `osm`).
- **`id`** is exactly `PoiMarker.Id` - verified byte-for-byte: the fountain response's own
  `id: 2325474` matches the request's `id` param exactly; same for the store's `id: 13315474`,
  which also matches the numeric id in the captured page's own `Referer` URL
  (`...?id=13315474...`).
- **`query`** (empty string here) only appeared on the `firm` call, not the `base` one - probably
  a search-term echo the desktop client always sends for the firm-detail panel, unused otherwise.
  Send an empty string for parity; not verified what a non-empty value does.
- Every other field of `options` is identical between the two captures - safe to treat as a fixed
  request shape (fetch photo previews, image aspect variants, allow Wikimedia photos, request
  cs/sk/en text), not something that needs to vary per-POI.

**Actionable finding for this app**: `PoiPlacement` (`MapRender.Shared/Poi/PoiPlacement.cs`,
consumed by `PoiModule`) currently carries `Id`/`TypeId`/`Lat`/`Lon`/`Title` but NOT `Source` -
that needs adding before `PoiModule`/`PlacePage` can build a real `detail` call for whatever POI
was tapped, since `Source` is exactly `idType` above and is only available from the original
`lookupbox` marker, not derivable from anything already stored per-placement.

## The `detail` response

Same framing as `lookupbox` (`FrpcReader.Decode` already handles this) - a `Response` message
whose single value is a struct: `{poi: {...}, status: 200, statusMessage: "Ok"}`. The `poi` struct
is large; fields relevant for a real place page (both samples had all of these):

- `title`, `typeId`, `typeName` - display name and category, same as `lookupbox` markers already
  carry.
- `mark: {lat, lon, inaccurate}` - same coordinate pair `lookupbox` already gives, so nothing new
  there; `inaccurate` is new (a "the pin position is approximate" flag).
- `extend.address` - structured address (`street`, `house_num` [firm only], `city`, `districts`,
  `regions`, `zip` [firm only], `country`).
- `extend.contact` (**firm only** - absent from the fountain/`base` sample) - `email`/`phone`/
  `www`, each `{label, value: [...]}`.
- `extend.poi.keyval` (**base only**) - ad-hoc key/value facts (fountain had `"nadmořská výška":
  "231 m"`, elevation).
- `opening` (**firm only**) - `actualState`/`actualStateCaption` ("closed"/"Zavřeno"),
  `seasons[].days{1..7}` with per-day `interval` (open/close minute-of-day pairs) and
  `specificationText` ("Otevřeno"/"Zavřeno").
- `review` (**firm only**) - `review_rating` (0-100), `review_rating_stars` (0-5, one decimal),
  `total` (review count), `review_tier_caption`-style text fields.
- `link.value[]` - `{text, url}` pairs, external reference links (Sochy a města, Katastr
  nemovitostí, firmy.cz, the business's own site).
- `partner.value[]` (firm only, when present) - franchise/chain badge (COOP in the sample) with
  its own logo image URL.
- `gallery[0]` - `{media: [{urls: {default, "1x1", "16x9"}}], sequence, total, type}`. Only ONE
  photo is embedded here (a preview) even when more exist - `total` is the real count. Matches
  `store_photosrequest.txt`'s own `"total":9` exactly, and the one embedded photo's URL
  (`.../m6PP3b.jpeg`) is literally `store_photosrequest.txt`'s first `mediaId` result - the
  gallery preview IS the first photo of the full gallery, not a separate curated pick.
- `source` - `"base"`/`"firm"`, same value the call itself was built from.
- `id` - same numeric id the call was built from (see above).

### The `{width}`/`{height}` resize query is unreliable - don't rely on it

`gallery[0].media[0].urls.*` (and `PoiPhotosClient`'s own `placeholder` URL type below) are
templates like `https://d48-a.sdn.cz/.../m6PP3b.jpeg?fl=res,{width},{height},1` - substitute real
numbers for the tokens and it's supposed to return a resized image. A real device test (and
direct `curl` probing from this environment) found the CDN's `fl=res,...` endpoint returns a bare
`400 Bad Request` for MOST substituted sizes, with no discernible rule - `300,300`/`400,400`
succeeded, `480,480` (and plenty of other, equally reasonable-looking sizes) consistently failed,
and even the photo's own TRUE pixel dimensions (`2200,1466`, from the same JSON payload) failed.
Repeating the same request minutes apart gave the same result each time (not rate-limiting/flake)
- this looks like only a small, undocumented set of already-cached sizes still serve, with the
resize backend itself effectively broken/unavailable for anything else. **The one thing that
reliably worked in every test: the bare URL with NO query string at all** (`.../m6PP3b.jpeg`,
no `?fl=...`) - always returns the original full-size image. This app's `PlacePage`/
`PlaceGalleryPage` strip the query entirely rather than substituting a size, and let the `Image`
element's own `Stretch="UniformToFill"` do the visual downscale/crop client-side instead.

## Photos ("see all X photos")

Plain REST, not FRPC at all - `store_photosrequest.txt` is a bare GET + JSON response, no
encoding, no auth headers captured:

```
GET https://api.mapy.com/szn/v1/media/poi/firm/{id}?lang=cs&sort=default&limit=100&offset=0
```
```json
{"total":9,"media":[{"mediaId":...,"urls":[{"type":"full","url":"..."},{"type":"placeholder","url":"...{width}...{height}..."}],"mark":{"lon":...,"lat":...},"width":...,"height":...,"date":"...","authorName":"...", ...}]}
```

Only captured for a `firm` POI - the path segment `firm` is almost certainly the same `idType`
string as the `detail` call (`base`/`firm`), i.e. `.../media/poi/base/{id}` for a plain POI's full
gallery, by direct analogy - **not independently confirmed**, worth a real capture before relying
on it. Only worth calling at all when `gallery[0].total` exceeds the embedded preview count (i.e.
> 1) - fetching it unconditionally for a 1-photo POI would be a wasted request.

## Reviews (individual, not just the aggregate score)

The `detail` response's own `review` struct is aggregate-only (`reviewCount`, `review_rating`,
`review_rating_stars`, ...) - `best_review`/`reviews_summary` are both `null` in every capture so
far, and the only URL in that struct (`review.url`) is an EXTERNAL link to firmy.cz's own review
page, not an internal API - it gives no hint of the real endpoint. Found by capturing the actual
"show reviews" click (`store_reviewsrequest.txt`) - plain REST GET, plain JSON, same `{source}/
{id}` path convention as the photos endpoint above:

```
GET https://mapy.com/api/reviews/v1/review/poi/firm/{id}?offset=0&limit=7&lang=cs&bestReviewsOnly=false&filterByLang=false&forceTranslation=true
```

Response: the same aggregate fields the `detail` response's own `review` struct already has,
PLUS a real `reviews[]` list: `{id, updated, rating (0-100), text, review_source
("mapy-aplikace"/"firmy"/"vyhledavani"/...), lang, actual, likes: {count}, reply, gallery: [],
user: {name, image_url, public_id, review_count, verified, hasPremium}}`. `offset`/`limit` paginate
it (`total` gives the real count, same shape as `detail`'s `review.total`); `text` is often empty
(a bare star rating with no written review). `bestReviewsOnly`/`filterByLang`/`forceTranslation`
are UI toggles the desktop client exposes - not verified with anything but the captured defaults.

Only captured for a `firm` (`.../poi/firm/{id}`) - by the same reasoning as the photos endpoint,
`.../poi/base/{id}` for a plain POI is a plausible but UNCONFIRMED guess by analogy, not captured.

## Weather forecast

Plain REST GET, plain JSON, no auth, called for every POI regardless of type (both samples used
the tapped POI's own `mark.lat/lon`):

```
GET https://mapy.com/api/weather/forecast?lon={lon}&lat={lat}&lang=cs
```

Response: `{categories: {...icon legend, not per-request data...}, current: {icon, isDay, temp,
fromStation}, daily: [{localDate, tempMin/Avg/Max, precip, snowPrecip, wind, windDir, sunrise,
sunset, weekday, icon}, ...]}` - a multi-day forecast, `current` is "now" at that location.

## Best-around (nearest Panorama/street-view point)

Plain REST GET, plain JSON, no auth - also keyed off the tapped POI's own lat/lon:

```
GET https://api.mapy.cz/v1/panorama/getbest?lon={lon}&lat={lat}&radius=50
```

Response: `{pid, azimuth, distance, lookDir, mark: {lat, lon, alt}, panInfo: {...tile/provider
metadata for actually rendering the panorama...}, radius}` - `pid` is the panorama's id,
`distance` is how far it is from the requested point (13m in the sample, well inside the 50m
`radius`). Note **`api.mapy.cz`** (the old TLD), not `mapy.com` like every other call here - a
different backend service.

## Summary for implementation

Everything needed to build a real place-detail page's MAIN panel (title, address, opening hours
for firms, aggregate review score, elevation/keyval for base POIs, external links, a photo
gallery preview) comes from ONE additional FRPC call (`detail`) reusing this repo's existing
`FrpcWriter`/`FrpcReader`/`PoiAggProtocol`-style plumbing verbatim - no new wire format to
implement. Everything else (full photo gallery, individual reviews, weather, best-around) is a
separate, independent, unauthenticated plain-REST/JSON call, all following the SAME `{source}/
{id}` (`base`/`firm`) path convention where they take a POI at all - weather/best-around are keyed
only on lat/lon instead, so those two are callable in parallel with `detail` rather than chained
after it; photos/reviews need `detail` to finish first only to know `source`, not because either
endpoint reads anything else `detail` returns. The one real prerequisite common to all of them is
threading `PoiMarker.Source` through to wherever `PlacePage` ends up building these requests - it
isn't in `PoiPlacement` today.
