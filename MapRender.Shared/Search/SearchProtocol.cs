using System;
using System.Collections.Generic;
using MapRender.Frpc;
using MapRender.Poi;

namespace MapRender.Search {
    /// <summary>One item of a search result, either from a full /api/search response or shaped
    /// by hand from a suggest hit that already carries id/source (see SuggestItem). Deliberately
    /// only the fields PlacePage/OpenPlaceRequested actually need plus a couple of display-only
    /// extras - PHONE-SEARCH-PLAN.md's "grow it alongside the UI" discipline, same as
    /// PlaceNavigationArgs. Field names/shape verified against a real decoded /api/search
    /// response (br4-research/searchdata/mcd-response.txt via Br4Decoder.exe frpcdump).</summary>
    public sealed class SearchResultItem {
        /// <summary>PoiPlacement/PlaceNavigationArgs' "PoiId" - together with Source, the key
        /// PlacePage needs to fetch its own detail/photos/reviews.</summary>
        public long Id;

        /// <summary>"firm"/"base"/... - same meaning as PoiMarker.Source/PlaceNavigationArgs.Source.</summary>
        public string Source;

        public string Title;

        /// <summary>Address/category line shown under the title in mapy.com's own results list
        /// (e.g. "Restaurace a pohostinství, U Fortny 49/10, Opava - Město, Česko").</summary>
        public string SecondRow;

        /// <summary>"premise"/... - coarse result category, display-only for now.</summary>
        public string Category;

        public long PoiTypeId;

        /// <summary>"poi" in every sample seen so far - other values (address, region, ...) are
        /// expected to exist; kept raw rather than modeled as an enum until a sample shows one.</summary>
        public string ResultType;

        public double Lat;
        public double Lon;

        /// <summary>Response's own relevance ranking - result[] arrives pre-sorted by this,
        /// highest first. SearchPanel.SortResultsByDistance deliberately re-sorts the drawer by
        /// distance instead (explicit request, 2026-09-10) - this field is kept for anything that
        /// still wants the server's own ordering (e.g. debugging a weird match).</summary>
        public double Relevance;

        /// <summary>Real device km, but measured from the SEARCH VIEWPORT'S CENTER, not from
        /// the user - verified against the capture (item[0]'s 11.5259 matches a flat-earth
        /// distance from the request bbox's own centre to item[0].mark, to ~0.1%; item[1]
        /// likewise). A UI wanting "distance from me" needs a real GPS fix and must compute it
        /// itself (Lat/Lon above + the fix) rather than trusting this field for that.</summary>
        public double SimplifiedDistanceKm;

        /// <summary>40px icon URL (icon["2"] - three sizes come back, see PHONE-SEARCH-UI-
        /// PLAN.md's "Result icons" section), on d48-a.sdn.cz - NOT a mapy.cz/mapy.com host, so
        /// ProxySettings/MapyHttpClient.GetBytes leaves it alone (goes direct), same as
        /// PlacePage's own preview-photo URL. Null if this item had no icon.</summary>
        public string IconUrl;

        /// <summary>The full decoded struct for this item, untouched - escape hatch for any
        /// field not modeled above (bbox, popularity, ...), same convention as
        /// PoiMarker.RawFields.</summary>
        public IDictionary<string, object> RawFields;

        internal static SearchResultItem FromFrpc(IDictionary<string, object> dict) {
            var item = new SearchResultItem { RawFields = dict };

            object v;
            if (dict.TryGetValue("id", out v)) item.Id = ToLong(v);
            if (dict.TryGetValue("source", out v)) item.Source = v as string;
            if (dict.TryGetValue("title", out v)) item.Title = v as string;
            if (dict.TryGetValue("secondRow", out v)) item.SecondRow = v as string;
            if (dict.TryGetValue("category", out v)) item.Category = v as string;
            if (dict.TryGetValue("poiTypeId", out v)) item.PoiTypeId = ToLong(v);
            if (dict.TryGetValue("resultType", out v)) item.ResultType = v as string;
            if (dict.TryGetValue("relevance", out v)) item.Relevance = ToDouble(v);
            if (dict.TryGetValue("simplifiedDistance", out v)) item.SimplifiedDistanceKm = ToDouble(v);

            object iconObj;
            if (dict.TryGetValue("icon", out iconObj)) {
                var iconDict = iconObj as IDictionary<string, object>;
                object urlObj;
                if (iconDict != null && iconDict.TryGetValue("2", out urlObj)) item.IconUrl = urlObj as string;
            }

            object markObj;
            if (dict.TryGetValue("mark", out markObj)) {
                var markDict = markObj as IDictionary<string, object>;
                if (markDict != null) {
                    object lat, lon;
                    if (markDict.TryGetValue("lat", out lat)) item.Lat = ToDouble(lat);
                    if (markDict.TryGetValue("lon", out lon)) item.Lon = ToDouble(lon);
                }
            }

            return item;
        }

        private static long ToLong(object value) { return value == null ? 0 : Convert.ToInt64(value); }
        private static double ToDouble(object value) { return value == null ? 0.0 : Convert.ToDouble(value); }

        public override string ToString() {
            return string.Format("[{0}/{1}] {2} - {3}", Source, Id, Title, SecondRow);
        }
    }

    /// <summary>Parsed /api/search response - see SearchProtocol.ParseSearchResponse.</summary>
    public sealed class SearchResult {
        public long Status;
        public string StatusMessage;
        public long ResultCount;
        public long TotalCount;
        public List<SearchResultItem> Items = new List<SearchResultItem>();
    }

    /// <summary>
    /// The wire half of mapy.com's /api/search endpoint (full-text search, as opposed to
    /// /api/suggest/'s plain-JSON autocomplete - see SuggestClient for that one). Same FRPC
    /// protocol and the same "build request bytes / parse response bytes, no HTTP stack of its
    /// own" split as PoiAggProtocol, which this was modeled on directly.
    ///
    /// Request/response shape reverse-engineered from a real captured pair this session
    /// (br4-research/searchdata/mcd-request.txt + mcd-response.txt, both decodable via
    /// Br4Decoder.exe frpcdump) - see br4-research/PHONE-SEARCH-PLAN.md for the full writeup,
    /// including the CR/LF + mojibake double-corruption the request capture needed undoing.
    /// </summary>
    public static class SearchProtocol {
        public const string DefaultEndpoint = "https://mapy.com/api/search";
        public const string FrpcMethod = "complexSearch";
        public const string ContentType = "application/x-frpc";

        /// <summary>Builds the request bytes for a "complexSearch" call. Argument shape mirrors
        /// the captured mcd-request.txt exactly: (phrase, {allowCorr, autoCorr, personalize,
        /// zoom, from/toLongitude, from/toLatitude, limit, lang}). viewport's four corners go in
        /// as the bbox mapy.com's own client sends (min/max lon/lat, NOT center+radius) - same
        /// BoundingBox already used by PoiAggProtocol.BuildLookupBox.</summary>
        public static byte[] BuildComplexSearch(string phrase, BoundingBox viewport, int zoom, SearchOptions options) {
            if (phrase == null) throw new ArgumentNullException(nameof(phrase));
            options = options ?? new SearchOptions();

            var conf = new Dictionary<string, object>();
            conf["allowCorr"] = options.AllowCorrection;
            conf["autoCorr"] = options.AutoCorrection;
            conf["personalize"] = (long)(options.Personalize ? 1 : 0);
            conf["zoom"] = (long)zoom;
            conf["fromLongitude"] = viewport.MinLon;
            conf["toLongitude"] = viewport.MaxLon;
            conf["fromLatitude"] = viewport.MinLat;
            conf["toLatitude"] = viewport.MaxLat;
            conf["limit"] = (long)options.Limit;
            conf["lang"] = options.Languages;

            var parameters = new List<object> { phrase, conf };
            return FrpcWriter.BuildCall(FrpcMethod, parameters);
        }

        /// <summary>Parses a complexSearch response - live or replayed from a disk capture.</summary>
        public static SearchResult ParseSearchResponse(byte[] data) {
            if (data == null) throw new ArgumentNullException(nameof(data));
            FrpcMessage msg = FrpcReader.Decode(data);
            if (msg.Type != FrpcMessageType.Response)
                throw new FrpcParseException("Expected an FRPC Response message, got " + msg.Type);

            var root = msg.Value as IDictionary<string, object>;
            if (root == null)
                throw new FrpcParseException("FRPC response value was not a struct (got " +
                    (msg.Value == null ? "null" : msg.Value.GetType().Name) + ")");

            var result = new SearchResult();

            object v;
            if (root.TryGetValue("status", out v)) result.Status = Convert.ToInt64(v);
            if (root.TryGetValue("statusMessage", out v)) result.StatusMessage = v as string;
            if (root.TryGetValue("resultCount", out v)) result.ResultCount = Convert.ToInt64(v);
            if (root.TryGetValue("totalCount", out v)) result.TotalCount = Convert.ToInt64(v);

            object resultObj;
            if (root.TryGetValue("result", out resultObj)) {
                var list = resultObj as List<object>;
                if (list != null) {
                    foreach (object entry in list) {
                        var dict = entry as IDictionary<string, object>;
                        if (dict != null) result.Items.Add(SearchResultItem.FromFrpc(dict));
                    }
                }
            }

            return result;
        }
    }

    /// <summary>Tunables for BuildComplexSearch - defaults match the captured request exactly.</summary>
    public sealed class SearchOptions {
        public bool AllowCorrection = true;
        public bool AutoCorrection = true;
        public bool Personalize = true;

        /// <summary>Captured value was 200 - plenty; the UI decides how many of the returned
        /// items to actually show.</summary>
        public int Limit = 200;

        public List<string> Languages = new List<string> { "cs", "sk", "en" };
    }
}
