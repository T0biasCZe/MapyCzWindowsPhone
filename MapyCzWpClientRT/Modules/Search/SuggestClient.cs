using System;
using System.Collections.Generic;
using System.Text;
using Windows.Data.Json;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Modules.Search
{
    /// <summary>One /api/suggest/ hit. Field names below are verified against two real captures
    /// hit directly (mapy.com is plain public HTTPS, unlike vectmap.mapy.cz - see
    /// br4-research/searchdata/suggest-opav-sample.json and suggest-mcdonalds-sample.json),
    /// replacing an earlier best-effort guess that turned out wrong on-device (blank suggestion
    /// rows - the real shape is a top-level "category" plus a "userData" struct, not "name"/
    /// "title"/"position" at the item's own level). RawFields is the escape hatch for anything
    /// not modeled below.</summary>
    public sealed class SuggestItem
    {
        /// <summary>userData.suggestFirstRow - the main line shown in the dropdown.</summary>
        public string Text;

        /// <summary>userData.suggestSecondRow - the subtitle line.</summary>
        public string Subtitle;

        /// <summary>Top-level "category" - "premise" (a real business/POI), "municipality_cz",
        /// "street_cz", "query" (a plain "often searched" text suggestion with no real target -
        /// latitude/longitude are 0 for these, see the sample), and presumably others not yet
        /// seen. Display/branching hint, not modeled as an enum.</summary>
        public string Category;

        /// <summary>True when userData.latitude/longitude are a real (non-zero) position -
        /// false for "query" category hits, which carry 0/0. Tapping a suggestion with a
        /// position can center the map immediately without waiting on a full search.</summary>
        public bool HasPosition;
        public double Lat;
        public double Lon;

        /// <summary>True only for a real POI hit (Category=="premise", Source is "firm"/"base") -
        /// tapping this can jump straight to PlacePage via OpenPlaceRequested, the same shortcut
        /// mapy.com's own suggest dropdown takes. Deliberately NOT set for municipality/street/
        /// query hits even though those also carry an id+source in userData (e.g. source="muni"/
        /// "stre"/"query") - PlacePage's own detail fetch expects a POI source, and a "query" hit
        /// isn't a place at all (id/source there identify the SAVED QUERY, not a location).</summary>
        public bool HasPlaceId;
        public long Id;
        public string Source;

        /// <summary>id+source for ANY result type that carries one - unlike HasPlaceId, which is
        /// deliberately narrowed to POI sources PlacePage can open. Route planning needs addr/pubt/
        /// osm etc too (a captured car route starts from {id: 11188625, source: "addr"}, category
        /// "address_cz", which HasPlaceId drops on the floor). When HasPlaceId is also true, these
        /// two pairs are identical - this is a superset, not an alternative encoding.</summary>
        public bool HasRouteTarget;
        public long RouteId;
        public string RouteSource;

        public IDictionary<string, object> RawFields;

        public override string ToString()
        {
            return Text + (string.IsNullOrEmpty(Subtitle) ? "" : " (" + Subtitle + ")");
        }
    }

    /// <summary>
    /// The wire half of mapy.com's /api/suggest/ endpoint - plain REST GET + JSON (no FRPC,
    /// unlike SearchProtocol's /api/search), same "GetBytes + JsonObject.TryParse" shape as
    /// PoiReviewsClient/PoiPhotosClient. Captured URL shape:
    /// https://mapy.com/api/suggest/?count=8&amp;phrase=...&amp;lon=...&amp;lat=...&amp;zoom=...
    ///   &amp;enableCategories=1&amp;lang=cs%2Csk%2Cen&amp;personalize=1&amp;includeNonEntityTypes=1
    ///   &amp;userLat=...&amp;userLon=...&amp;userAccuracy=...
    ///
    /// Response shape (verified against br4-research/searchdata/suggest-*-sample.json):
    /// { "result": [ { "category": "premise", "userData": { "suggestFirstRow", "suggestSecondRow",
    ///   "latitude", "longitude", "id", "source", "resultType", ... } }, ... ] } - see ParseItem.
    /// </summary>
    public static class SuggestClient
    {
        private const string BaseUrl = "https://mapy.com/api/suggest/";

        /// <summary>Fetches up to `count` suggestions for `phrase`, biased toward the given map
        /// viewport center (lon/lat/zoom) and, if known, the user's real GPS fix (userLat/
        /// userLon/userAccuracy - 0 is fine when there's no fix, matches the captured samples'
        /// own occasional low-confidence values). Returns an empty list (never null) on any
        /// failure or empty phrase - same graceful-miss contract as every other client in this
        /// app. Runs its HTTP synchronously (MapyHttpClient.GetBytes blocks on the WinRT task) -
        /// call this off the UI thread.</summary>
        public static List<SuggestItem> SearchSuggest(string phrase, double lon, double lat, int zoom,
            double userLat = 0, double userLon = 0, double userAccuracy = 0, int count = 8)
        {
            var result = new List<SuggestItem>();
            if (string.IsNullOrEmpty(phrase)) return result;

            string url = BaseUrl + "?count=" + count +
                "&phrase=" + Uri.EscapeDataString(phrase) +
                "&lon=" + lon.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                "&lat=" + lat.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                "&zoom=" + zoom +
                "&enableCategories=1&lang=cs%2Csk%2Cen&personalize=1&includeNonEntityTypes=1" +
                "&userLat=" + userLat.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                "&userLon=" + userLon.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                "&userAccuracy=" + userAccuracy.ToString(System.Globalization.CultureInfo.InvariantCulture);

            byte[] bytes = MapyHttpClient.GetBytes(url);
            if (bytes == null) return result;

            try
            {
                string json = Encoding.UTF8.GetString(bytes, 0, bytes.Length);
                JsonObject root;
                if (!JsonObject.TryParse(json, out root)) return result;
                if (!root.ContainsKey("result")) return result;

                foreach (IJsonValue itemValue in root.GetNamedArray("result"))
                {
                    if (itemValue.ValueType != JsonValueType.Object) continue;
                    SuggestItem item = ParseItem(itemValue.GetObject());
                    if (item != null) result.Add(item);
                }
            }
            catch
            {
                return new List<SuggestItem>();
            }

            return result;
        }

        private static SuggestItem ParseItem(JsonObject obj)
        {
            var item = new SuggestItem();

            item.Category = FirstString(obj, "category");

            JsonObject userData = obj.ContainsKey("userData") && obj.GetNamedValue("userData").ValueType == JsonValueType.Object
                ? obj.GetNamedObject("userData") : null;
            if (userData == null) return null; // every real result shape carries this - nothing usable without it

            item.Text = FirstString(userData, "suggestFirstRow");
            item.Subtitle = FirstString(userData, "suggestSecondRow");

            double lat, lon;
            if (TryGetNumber(userData, "latitude", out lat) && TryGetNumber(userData, "longitude", out lon)
                && (lat != 0 || lon != 0)) // a "query" (often-searched-text) hit carries 0/0, not a real place
            {
                item.Lat = lat;
                item.Lon = lon;
                item.HasPosition = true;
            }

            double id;
            string source = FirstString(userData, "source");
            bool haveId = TryGetNumber(userData, "id", out id);

            if (item.Category == "premise" && (source == "firm" || source == "base") && haveId)
            {
                item.Id = (long)id;
                item.Source = source;
                item.HasPlaceId = true;
            }

            // Superset of HasPlaceId - any result carrying a usable id+source, regardless of
            // category/source. Covers addr/pubt/osm/muni/stre etc, which routing needs but
            // PlacePage's narrower contract above must not start accepting.
            if (haveId && !string.IsNullOrEmpty(source))
            {
                item.RouteId = (long)id;
                item.RouteSource = source;
                item.HasRouteTarget = true;
            }

            if (string.IsNullOrEmpty(item.Text) && !item.HasPosition && !item.HasPlaceId && !item.HasRouteTarget)
                return null; // nothing usable came out of this entry at all

            return item;
        }

        private static string FirstString(JsonObject obj, params string[] keys)
        {
            foreach (string key in keys)
            {
                if (obj.ContainsKey(key) && obj.GetNamedValue(key).ValueType == JsonValueType.String)
                {
                    string s = obj.GetNamedString(key, "");
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            return null;
        }

        private static bool TryGetNumber(JsonObject obj, string key, out double value)
        {
            value = 0;
            if (!obj.ContainsKey(key)) return false;
            IJsonValue v = obj.GetNamedValue(key);
            if (v.ValueType != JsonValueType.Number) return false;
            value = v.GetNumber();
            return true;
        }
    }
}
