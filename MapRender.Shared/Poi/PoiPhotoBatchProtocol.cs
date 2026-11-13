using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using MapRender.Frpc;

namespace MapRender.Poi {
    /// <summary>
    /// One result's decoded photo, from a PoiPhotoBatchProtocol "description" call. Only the
    /// thumbnail shape is modeled - description/review data rides along in the same response
    /// (see PHONE-SEARCH-PHOTOS-PLAN.md) but nothing needs it yet.
    /// </summary>
    public sealed class PoiPhoto {
        /// <summary>media.urls.default - a TEMPLATE URL containing literal "{width}"/"{height}"
        /// placeholders (unlike /api/search's own icon field, which is already a resolved pixel
        /// size). Caller must substitute real dimensions before use - see
        /// PoiPhotoBatchProtocol.ResolveThumbnailUrl.</summary>
        public string ThumbnailUrlTemplate;

        /// <summary>The full decoded struct for this poi[] entry, untouched - escape hatch for
        /// title/description/review fields riding along in the same response, not modeled here.</summary>
        public IDictionary<string, object> RawFields;
    }

    /// <summary>
    /// The wire half of mapy.com's /poiagg "description" call - a SECOND, batched FRPC method on
    /// the same endpoint PoiAggProtocol's "lookupbox" already targets, used by the real mapy.cz
    /// web client to backfill photos (and description/reviews) for a page of search results in
    /// one shot, since /api/search's own "icon" field is empty for most real results (see
    /// PHONE-SEARCH-PHOTOS-PLAN.md for the full writeup and the captured samples this was decoded
    /// from). No HTTP stack of its own, same split as PoiAggProtocol.
    /// </summary>
    public static class PoiPhotoBatchProtocol {
        public const string FrpcMethod = "description";

        /// <summary>
        /// Builds the request bytes for a batch of results, keyed by their own Source
        /// ("firm"/"osm"/...) - verified byte-for-byte against a real captured request
        /// (br4-research/searchdata/poiagg-request-raw.bin): arg[0] is a struct of
        /// source -&gt; [ids...] arrays (one key per distinct source actually present, never an
        /// empty array for a source with no ids), arg[1] is a fixed options struct.
        /// </summary>
        public static byte[] BuildBatchRequest(IEnumerable<PoiPhotoRequestItem> items, string query) {
            if (items == null) throw new ArgumentNullException(nameof(items));

            var bySource = new Dictionary<string, List<object>>();
            foreach (PoiPhotoRequestItem item in items) {
                if (item.Source == null) continue;
                List<object> ids;
                if (!bySource.TryGetValue(item.Source, out ids))
                    bySource[item.Source] = ids = new List<object>();
                ids.Add(item.Id);
            }

            var idsArg = new Dictionary<string, object>();
            foreach (KeyValuePair<string, List<object>> kv in bySource) idsArg[kv.Key] = kv.Value;

            // Sent exactly as captured from the real web client - see PHONE-SEARCH-PHOTOS-PLAN.md's
            // "not decided yet" section on whether this can safely be trimmed down later.
            var optionsArg = new Dictionary<string, object> {
                ["fetchPhoto"] = true,
                ["ratios"] = new List<object> { "default", "1x1", "16x9" },
                ["lang"] = new List<object> { "cs", "sk", "en" },
                ["query"] = query ?? "",
                ["reviews"] = true,
                ["wikimedia"] = true,
            };

            return FrpcWriter.BuildCall(FrpcMethod, new List<object> { idsArg, optionsArg });
        }

        /// <summary>
        /// Parses a "description" response into a dictionary keyed by "source/id" - the response's
        /// own poi[] array is NOT positionally aligned with the request's id lists (verified
        /// against a real capture: poi[0] answered the request's SECOND osm id, not its first), so
        /// every caller must look results up by this key, never by array index.
        /// </summary>
        public static Dictionary<string, PoiPhoto> ParseBatchResponse(byte[] data) {
            if (data == null) throw new ArgumentNullException(nameof(data));
            FrpcMessage msg = FrpcReader.Decode(data);
            if (msg.Type != FrpcMessageType.Response)
                throw new FrpcParseException("Expected an FRPC Response message, got " + msg.Type);

            var root = msg.Value as IDictionary<string, object>;
            var result = new Dictionary<string, PoiPhoto>();
            if (root == null) return result;

            object poiObj;
            if (!root.TryGetValue("poi", out poiObj)) return result;
            var poiList = poiObj as List<object>;
            if (poiList == null) return result;

            foreach (object entry in poiList) {
                var dict = entry as IDictionary<string, object>;
                if (dict == null) continue;

                object idObj, sourceObj;
                if (!dict.TryGetValue("id", out idObj)) continue;
                if (!dict.TryGetValue("source", out sourceObj)) continue;
                string source = sourceObj as string;
                if (source == null) continue;
                long id = Convert.ToInt64(idObj);

                var photo = new PoiPhoto { RawFields = dict };

                // media is legitimately ABSENT/empty on plenty of real entries (e.g. a
                // Wikipedia-only result with no photo) - that's a normal "no thumbnail for this
                // one" outcome, not a parse error.
                object mediaObj;
                if (dict.TryGetValue("media", out mediaObj)) {
                    var mediaDict = mediaObj as IDictionary<string, object>;
                    if (mediaDict != null) {
                        object urlsObj;
                        if (mediaDict.TryGetValue("urls", out urlsObj)) {
                            var urlsDict = urlsObj as IDictionary<string, object>;
                            if (urlsDict != null) {
                                object urlObj;
                                if (urlsDict.TryGetValue("default", out urlObj))
                                    photo.ThumbnailUrlTemplate = urlObj as string;
                            }
                        }
                    }
                }

                result[Key(source, id)] = photo;
            }

            return result;
        }

        /// <summary>rot,&lt;degrees&gt;,0 followed by a literal (URL-encoded) pipe, e.g.
        /// "rot,270,0%7Cres,...". Every captured template puts a rotate flag first when one is
        /// present at all - never after the resize flag, never a bare "|" (mapy.com's own client
        /// always percent-encodes it).</summary>
        private static readonly Regex RotateFlagPattern = new Regex(@"rot,(-?\d+),0%7C");

        /// <summary>Substitutes real pixel dimensions into a media.urls.* template (the literal
        /// "{width}"/"{height}" placeholders seen in every captured sample) - same idea as
        /// PoiDetail.GalleryPreviewUrlTemplate's own resolution step for PlacePage - AND strips a
        /// leading "rot,&lt;deg&gt;,0|" flag if present, returning that angle separately instead
        /// of leaving it in the URL.
        ///
        /// Real-device finding (2026-09-11): asking sdn.cz for rotate+resize together in one
        /// `fl=` - exactly what every captured template already has baked in
        /// (`fl=rot,270,0%7Cres,{width},{height},1`) - 400s. Verified directly: that exact URL
        /// with real dimensions substituted returned "Bad Request"; the same URL with the
        /// `rot,270,0%7C` prefix removed (`fl=res,96,96,1`) loaded fine. So the rotation this
        /// class used to leave in the URL has to be dropped from the request and applied
        /// client-side instead (a RenderTransform on the Image, not asked of the CDN) - see
        /// SearchPanel.xaml.cs's own SetIconUrl. Correct ONLY because every caller requests a
        /// SQUARE thumbnail (widthPx == heightPx): a square crop's bounding box is unchanged by a
        /// 90/270 degree rotation, so rotating the already-cropped square client-side lands in
        /// the exact same place a (broken) server-side rotate-then-crop would have - this would
        /// NOT hold for a non-square target size.</summary>
        public static string ResolveThumbnailUrl(string template, int widthPx, int heightPx, out int rotationDegrees) {
            rotationDegrees = 0;
            if (string.IsNullOrEmpty(template)) return null;

            string url = template;
            Match match = RotateFlagPattern.Match(url);
            if (match.Success) {
                int.TryParse(match.Groups[1].Value, out rotationDegrees);
                url = url.Remove(match.Index, match.Length);
            }

            return url.Replace("{width}", widthPx.ToString())
                       .Replace("{height}", heightPx.ToString());
        }

        /// <summary>The lookup key ParseBatchResponse's dictionary is keyed by - callers building
        /// their own lookups (e.g. matching a SearchResultItem back to its PoiPhoto) must use
        /// this, not roll their own concatenation.</summary>
        public static string Key(string source, long id) {
            return source + "/" + id;
        }
    }

    /// <summary>One item to request a photo for - just the two fields BuildBatchRequest needs,
    /// so callers aren't forced to depend on MapRender.Search's SearchResultItem type here.</summary>
    public struct PoiPhotoRequestItem {
        public string Source;
        public long Id;

        public PoiPhotoRequestItem(string source, long id) {
            Source = source;
            Id = id;
        }
    }
}
