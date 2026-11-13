using System;
using System.Collections.Generic;
using MapRender.Poi;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Modules.Search
{
    /// <summary>
    /// PHONE-SEARCH-PHOTOS-PLAN.md step 2 - thin client wrapper over PoiPhotoBatchProtocol, same
    /// split PoiModule.StartBlockFetch already uses for the "lookupbox" call: build request bytes,
    /// POST via MapyHttpClient (the one place this app's FRPC calls actually go over the wire),
    /// parse the response. One call per drawer population, not one per row - see the plan's own
    /// "batch scope" open question for what "per drawer population" ends up meaning (visible rows
    /// vs. the whole result set).
    ///
    /// Deliberately does NOT fetch the actual photo bytes - that's the ONE difference from
    /// PoiModule.ResolveIconImage's pattern the plan originally assumed, corrected after actually
    /// reading PlacePage.xaml.cs: its own cover photo is loaded with a plain
    /// `new BitmapImage(new Uri(url))`, no MapyHttpClient/proxy involved at all, because the
    /// sdn.cz media CDN these URLs point at is confirmed (real device + curl, see
    /// wp81-vectmap-tls-incompatible.md's correction) to be plain, open, unauthenticated HTTPS -
    /// unlike api.mapy.com's own gateway (MapyHttpClient.GetMediaBytes), which needs a
    /// Referer/API-key dance. So SearchPanel can do exactly what PlacePage already does: assign
    /// the resolved URL straight to an Image's BitmapImage source and let WinRT's own networking
    /// fetch it, no extra fetch-then-marshal-to-UI-thread step needed.
    /// </summary>
    public static class SearchPhotoClient
    {
        /// <summary>Default square-ish thumbnail size substituted into the "{width}"/"{height}"
        /// template - matches this app's small leading-column icon slot in a search result row,
        /// not the full-size gallery image PlacePage asks for. Bump if the row's icon column ever
        /// changes size. MUST stay square (width == height everywhere this is used) -
        /// PoiPhotoBatchProtocol.ResolveThumbnailUrl's own doc comment explains why a non-square
        /// size would make its client-side-rotation workaround wrong.</summary>
        public const int ThumbnailSizePx = 96;

        /// <summary>Fetches photos for a batch of results in one round trip, returning a
        /// source/id-keyed dictionary of already-resolved (real width/height substituted, rotate
        /// flag stripped out - see ResolveThumbnailUrl) thumbnails. Entries with no photo
        /// (legitimately common - see PoiPhotoBatchProtocol's own doc comment) or ids the
        /// response simply didn't answer are absent from the result, same graceful-miss contract
        /// as every other lookup in this codebase - never throws, returns an empty dictionary on
        /// total failure rather than null so callers don't need a null check on top of a
        /// TryGetValue.</summary>
        public static Dictionary<string, ResolvedThumbnail> FetchThumbnails(IEnumerable<PoiPhotoRequestItem> items, string query)
        {
            var result = new Dictionary<string, ResolvedThumbnail>();
            // Materialized once - items is only ever handed a List by SearchPanel today, but an
            // IEnumerable can only be walked once safely in general, and BuildBatchRequest below
            // already consumes it; .Count in the log lines needs a concrete list either way.
            var itemList = new List<PoiPhotoRequestItem>(items);

            byte[] req = PoiPhotoBatchProtocol.BuildBatchRequest(itemList, query);
            byte[] resp = MapyHttpClient.PostFrpc(PoiAggProtocol.DefaultEndpoint, req);
            if (resp == null)
            {
                // MapyHttpClient.PostFrpc already logged the actual reason under its own
                // "[MapyHttp]" tag (HTTP status / exception) - this just ties that back to the
                // search-photo feature for anyone scanning the log for "[SearchPhoto]".
                System.Diagnostics.Debug.WriteLine("[SearchPhoto] PostFrpc returned null for " + itemList.Count + " ids - see [MapyHttp] above");
                return result;
            }

            Dictionary<string, PoiPhoto> photos;
            try
            {
                photos = PoiPhotoBatchProtocol.ParseBatchResponse(resp);
            }
            catch (Exception ex)
            {
                // Malformed/unexpected response shape - degrade to "no thumbnails this round",
                // same as a network failure. Never surfaced to the user; the drawer's rows just
                // keep whatever placeholder/fallback they already show. Logged (unlike the old
                // silent version) since this is exactly the kind of failure that's otherwise
                // indistinguishable from "the server just had nothing to say".
                System.Diagnostics.Debug.WriteLine("[SearchPhoto] ParseBatchResponse failed for " + itemList.Count + " ids - " + ex);
                return result;
            }

            foreach (KeyValuePair<string, PoiPhoto> kv in photos)
            {
                if (string.IsNullOrEmpty(kv.Value.ThumbnailUrlTemplate)) continue;
                int rotationDegrees;
                string url = PoiPhotoBatchProtocol.ResolveThumbnailUrl(
                    kv.Value.ThumbnailUrlTemplate, ThumbnailSizePx, ThumbnailSizePx, out rotationDegrees);
                result[kv.Key] = new ResolvedThumbnail(url, rotationDegrees);
            }

            System.Diagnostics.Debug.WriteLine("[SearchPhoto] asked " + itemList.Count + " -> response had " +
                photos.Count + " poi entries -> " + result.Count + " with a usable photo");
            return result;
        }
    }

    /// <summary>A photo URL with the rotate flag PoiPhotoBatchProtocol.ResolveThumbnailUrl pulled
    /// out of it, so the caller can apply it client-side (see that method's own doc comment for
    /// why server-side rotate+resize together 400s). RotationDegrees is 0 for the (common) case
    /// where the template had no rotate flag at all.</summary>
    public struct ResolvedThumbnail
    {
        public string Url;
        public int RotationDegrees;

        public ResolvedThumbnail(string url, int rotationDegrees)
        {
            Url = url;
            RotationDegrees = rotationDegrees;
        }
    }
}
