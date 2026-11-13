# Plan: search result thumbnails via batched /api/poiagg "description" call

## Context

`/api/search`'s own `icon` field is unreliable — empty for 57/57 real results in a captured
`pivnice jamajka` search (`br4-research/searchdata/pivnice_jamajka-response.json`). The real
mapy.cz web client never relies on it: it fires a **second** request right after search, to the
same `/api/poiagg` endpoint `PoiAggProtocol` already targets for map markers, but a **different
FRPC method** — batching every visible result's id into one call and getting back photos (plus
descriptions/reviews) for all of them at once.

Both halves of that call are now fully decoded (this session, from
`br4-research/searchdata/poiag_photorequest.txt` — the response — and a raw request capture
reconstructed from the chat transcript, saved to
`br4-research/searchdata/poiagg-request-raw.bin`). Ground truth below; no more guessing needed.

## Decoded wire shape

**Request** — FRPC call, method **`"description"`**, two struct arguments:

```
arg[0] (id lists, keyed by SearchResultItem.Source):
  firm: [Int64...]   // present only when there are firm-sourced results
  osm:  [Int64...]   // present only when there are osm-sourced results

arg[1] (options, sent as literally captured):
  fetchPhoto: true
  ratios:     ["default", "1x1", "16x9"]
  lang:       ["cs", "sk", "en"]
  query:      "jamajka"           // the same text the user searched
  reviews:    true
  wikimedia:  true
```

Confirmed by decoding the raw captured bytes with `Br4Decoder.exe frpcdump` — dumps cleanly as
`type=Call, method=description`, `arg[0]: {firm:[7 ids], osm:[8 ids]}`, `arg[1]: {fetchPhoto,
ratios, lang, query, reviews, wikimedia}`. Only `firm`/`osm` appeared in this capture; other
`SearchResultItem.Source` values (if any exist) would presumably be additional keys the same way.

**Response** — struct with one field:

```
poi: [ { ...per-result fields... }, ... ]   // NOT positionally aligned with the request's id lists
```

Each `poi[]` entry carries (fields relevant here; there's a lot more — title, review, address,
etc., ignorable for this feature):

```
id:     Int64    // matches one of the request's firm/osm ids
source: String   // "osm" or "firm" - together with id, the correlation key back to the request
media:  {         // ABSENT/empty when the POI has no photo (e.g. the Jamaica-island wiki entry)
  id: Int64, type: "image", origin: String, authorName/authorImage/authorId, userPublicId,
  urls: {
    "16x9":   "https://d34-a.sdn.cz/.../XXXXXX.jpeg?fl=rot,270,0|res,{width},{height},3",
    "1x1":    "https://d34-a.sdn.cz/.../XXXXXX.jpeg?fl=rot,270,0|res,{width},{height},3",
    "default":"https://d34-a.sdn.cz/.../XXXXXX.jpeg?fl=rot,270,0|res,{width},{height},1"
  }
}
```

Verified against two real entries in the capture: `id=388/source=osm` (Jamaica the country) came
back with a real `media.urls` block; `id=1187124257/source=osm` (Jamaica the island, a
Wikipedia-only entry) came back with `media:` empty — confirms `media` is optional per item, not
always present. A `firm`-sourced entry (`id=12985655`, "Pivnice Jamajka" itself) also came back
with the same `urls.{16x9,1x1,default}` shape on the same `d34-a.sdn.cz` host the working
`PlacePage` cover photo already uses. **The URLs are templates** — literal `{width}`/`{height}`
placeholders, unlike `/api/search`'s own (rarely-populated) already-resolved icon URLs — so the
client must substitute real pixel dimensions before use, same idea as `PoiDetail
.GalleryPreviewUrlTemplate` already does for `PlacePage`.

**Correlation is by `(source, id)` pair, NOT array position** — response order does not match
request order (in the capture, `poi[0]` was `osm id=1187124257` while the request's `osm` array
listed `388` first). Any implementation must build a lookup dictionary keyed by `source+"/"+id`,
never assume index `i` of the response answers index `i` of the request.

## Design

### 1. New protocol class — `MapRender.Shared/Poi/PoiPhotoBatchProtocol.cs`

Modeled directly on `PoiAggProtocol.cs`'s split (build bytes / parse bytes, no HTTP of its own):

```csharp
public static class PoiPhotoBatchProtocol {
    public const string FrpcMethod = "description";
    // Reuses PoiAggProtocol.DefaultEndpoint / ContentType - same endpoint, different method.

    public static byte[] BuildBatchRequest(IEnumerable<SearchResultItem> items, string query) {
        var bySource = new Dictionary<string, List<object>>(); // "firm"/"osm" -> id list
        foreach (var item in items) {
            List<object> list;
            if (!bySource.TryGetValue(item.Source, out list))
                bySource[item.Source] = list = new List<object>();
            list.Add(item.Id);
        }
        var idsArg = new Dictionary<string, object>();
        foreach (var kv in bySource) idsArg[kv.Key] = kv.Value;

        var optionsArg = new Dictionary<string, object> {
            ["fetchPhoto"] = true,
            ["ratios"] = new List<object> { "default", "1x1", "16x9" },
            ["lang"] = new List<object> { "cs", "sk", "en" },   // see open question below
            ["query"] = query ?? "",
            ["reviews"] = true,
            ["wikimedia"] = true,
        };
        return FrpcWriter.BuildCall(FrpcMethod, new List<object> { idsArg, optionsArg });
    }

    public static Dictionary<string, PoiPhoto> ParseBatchResponse(byte[] data) {
        // decode via FrpcReader.Decode, walk root["poi"] (List<object> of struct dicts),
        // key each by dict["source"] + "/" + dict["id"], pull dict["media"]["urls"] (may be
        // absent - IDictionary.TryGetValue at every level, never assume presence).
    }
}

public sealed class PoiPhoto {
    public string ThumbnailUrlTemplate;  // media.urls.default (or 16x9 - see open question)
    // description/review fields are IN the response too if ever wanted later; not extracted now.
}
```

Key/value extraction must be defensive the same way `PoiMarker.FromFrpc`/`PoiLookupResult`
already are (`TryGetValue` at every level, degrade to "no photo for this id" rather than throw) —
a `media`-less entry (the Jamaica-island case) is a normal, expected shape, not an error.

### 2. Client wrapper — `MapyCzWpClientRT/Modules/Search/SearchPhotoClient.cs`

Thin static wrapper, same shape `PoiModule`'s `StartBlockFetch` already uses for `lookupbox`:

```csharp
byte[] req  = PoiPhotoBatchProtocol.BuildBatchRequest(items, query);
byte[] resp = MapyHttpClient.PostFrpc(PoiAggProtocol.DefaultEndpoint, req);
var photos  = PoiPhotoBatchProtocol.ParseBatchResponse(resp);
```

One call per drawer population (or per scroll-driven re-fetch — see open question), not per row.

### 3. Wire into `Controls/SearchPanel.xaml.cs`

- After `ShowDrawer()` builds the result rows, fire one `_context`-style background fetch (this
  control isn't a module, so check how it currently reaches background/UI-thread helpers — likely
  through whatever `IModuleContext`-equivalent it already holds, or a raw
  `Windows.System.Threading.ThreadPool.RunAsync` + `Dispatcher.RunAsync` pair if it has no
  `_context`) for the *currently visible* rows' `(Source, Id)` pairs.
- On completion, look up each visible row's `SearchResultItem` in the returned dictionary by
  `Source + "/" + Id`; if a `PoiPhoto` with a `ThumbnailUrlTemplate` came back, substitute real
  pixel dimensions (something like `IconThumbnailPx = 96`, matching `res,{width},{height},N` in
  the template — `String.Replace("{width}", px).Replace("{height}", px)`), then set that row's
  `Image.Source` via the SAME async-fetch-then-UI-thread-assign pattern `PoiModule
  .ResolveIconImage` already uses for map icons.
- This **replaces** the current direct `new BitmapImage(new Uri(item.IconUrl))` guess in
  `BuildResultRow` (and the diagnostic `ImageFailed`/`ImageOpened` logging added to debug this —
  remove both once the batch path is confirmed working; a real, known-good fetch pipeline doesn't
  need the same "is this URL even real" logging).
- Keep `SearchResultItem.IconUrl`/the `/api/search` `icon` field parsing as a **cheap fallback
  only** (already built, occasionally populated) — try it first if present, else fall back to the
  batch result once it lands. Never block row rendering on the batch fetch; rows show their normal
  placeholder immediately and photos pop in as they arrive, same UX as `PoiModule`'s icons.

### 4. Cache

A small in-memory dictionary keyed by `source+"/"+id` (living as long as `SearchPanel` does) is
enough to start — the same POI can resurface across different searches (or as batches expand while
scrolling) within one session, avoiding a re-fetch. A disk cache modeled on `PoiIconCache` (which
already caches decoded map-marker PNGs) is a reasonable follow-on if it proves worth persisting
across app launches, not needed for a first working version.

## Not decided yet / needs a call before wiring step 3

- **Batch scope**: cap the batch to the rows actually visible in the (possibly short, possibly
  50+-result) drawer, re-fetching (or fetching-ahead) as the user scrolls — vs. fetching the whole
  result set up front. Visible-only is almost certainly right given the endpoint takes an explicit
  id list (no pagination concept of its own) and a 50+-item single request is wasteful when the
  drawer shows ~4-5 rows at a time before scrolling.
- **`lang`/`query`/`reviews`/`wikimedia`**: unclear whether these are required as captured for the
  request to succeed, or whether they're the actual web UI's own extra asks (reviews/wiki panels)
  unrelated to just getting a photo. Safest first pass: send exactly as captured (all five
  present, `query` = the real search text) — trim down only after confirming a slimmer request
  (e.g. dropping `reviews`/`wikimedia`, or hardcoding `lang` to the app's own current language
  instead of the captured `["cs","sk","en"]`) still returns `media` correctly, since an unverified
  trim risks silently losing photos with no error (the same silent-failure trap `BitmapImage`
  already caught us on once this session).
- **Which URL variant to use**: `media.urls.default` vs `16x9` vs `1x1` — the drawer row's icon
  slot is roughly square (currently a fixed-width leading column), so `1x1` (or `default`, which
  in the capture used the same base image just a different `fl=` crop flag) is the more plausible
  fit than `16x9`; confirm against the actual row layout once building this, not just from the
  captured field names.

## Implementation order

1. `PoiPhotoBatchProtocol.cs` (build + parse), unit-testable standalone against the already-saved
   `poiagg-request-raw.bin` (build side, compare byte-for-byte or field-for-field) and
   `poiag_photorequest.txt` (parse side, compare against the `scratch_frpcdump.txt` dump already
   produced this session).
2. `SearchPhotoClient.cs` thin wrapper.
3. Wire into `SearchPanel.xaml.cs` — visible-rows-only batch, cache, fallback-to-`IconUrl`-first,
   remove the old direct-load + debug logging once confirmed.
4. Device-verify: drawer thumbnails load for both `firm` and `osm` results (including non-Czech
   ones, e.g. re-run the "pivnice jamajka"-style search against a German/Austrian POI to confirm
   the earlier "no icon outside Czechia" symptom is actually fixed, not just coincidentally
   working for Czech firms).
