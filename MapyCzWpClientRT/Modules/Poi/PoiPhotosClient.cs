using System;
using System.Collections.Generic;
using System.Text;
using Windows.Data.Json;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Modules.Poi
{
    /// <summary>One photo from the full-gallery endpoint - see PoiPhotosClient's own doc comment.</summary>
    public sealed class PoiPhotoInfo
    {
        /// <summary>The "placeholder" URL variant, which still has literal "{width}"/"{height}"
        /// tokens in it - same substitution convention PoiDetail.GalleryPreviewUrlTemplate uses.
        /// Falls back to "full" (no tokens, a fixed 2200x2200-ish size) if "placeholder" is ever
        /// missing - still displays correctly, just not resized to exactly what was asked for.</summary>
        public string UrlTemplate;

        public string AuthorName;
        /// <summary>Raw wire value ("2023-01-09T10:21:47") - kept as a string and formatted only
        /// where actually displayed (PlaceGalleryPage's own FormatPhotoDate), same convention
        /// PoiTransportTime.TimeIso already uses for the same reason.</summary>
        public string DateTaken;
        public int ViewCount;
        public int LikeCount;
    }

    /// <summary>
    /// PHONE-POI-PLAN "place page" follow-on - the REST (not FRPC) endpoint behind a place's
    /// full photo gallery ("see all N photos", reached by tapping the one preview photo the
    /// detail/FRPC response already embeds). Reverse-engineered capture + full writeup:
    /// br4-research/poidata/POI-DETAIL-PROTOCOL.md's "Photos" section.
    ///
    /// Only ever worth calling when PoiDetail.GalleryTotal > 1 (a single-photo POI has nothing
    /// more to fetch) - callers should check that before calling FetchPhotos, not rely on this
    /// class to short-circuit it.
    /// </summary>
    public static class PoiPhotosClient
    {
        private const string BaseUrl = "https://api.mapy.com/szn/v1/media/poi/";

        /// <summary>Plain REST GET + JSON, not FRPC - reuses MapyHttpClient.GetBytes (same
        /// graceful-miss contract: null on any failure) rather than PostFrpc. source/id are
        /// PoiPlacement.Source/Id, exactly like PoiDetailProtocol.BuildDetailCall's own
        /// parameters - "{source}/{id}" is the same path convention that call's idType/id pair
        /// uses. Returns an empty list (never null) on any failure or malformed response - same
        /// graceful-miss discipline every other POI fetch in this app already follows.</summary>
        public static List<PoiPhotoInfo> FetchPhotos(string source, long id)
        {
            var result = new List<PoiPhotoInfo>();

            string url = BaseUrl + Uri.EscapeDataString(source ?? "base") + "/" + id +
                "?lang=cs&sort=default&limit=100&offset=0";
            // Not the plain GetBytes every other api.mapy.com call here uses - this specific
            // gateway route requires MediaApiKey + Referer/Origin, see GetMediaBytes' own doc
            // comment for why (401/403 without it, confirmed on a real device: "Žádné
            // fotografie" for every place, even ones with real photos).
            byte[] bytes = MapyHttpClient.GetMediaBytes(url);
            if (bytes == null) return result;

            try
            {
                string json = Encoding.UTF8.GetString(bytes, 0, bytes.Length);
                JsonObject root;
                if (!JsonObject.TryParse(json, out root)) return result;
                if (!root.ContainsKey("media")) return result;

                foreach (IJsonValue mediaValue in root.GetNamedArray("media"))
                {
                    if (mediaValue.ValueType != JsonValueType.Object) continue;
                    JsonObject media = mediaValue.GetObject();
                    if (!media.ContainsKey("urls")) continue;

                    string placeholder = null, full = null;
                    foreach (IJsonValue urlValue in media.GetNamedArray("urls"))
                    {
                        if (urlValue.ValueType != JsonValueType.Object) continue;
                        JsonObject urlObj = urlValue.GetObject();
                        string type = urlObj.ContainsKey("type") ? urlObj.GetNamedString("type", "") : "";
                        string url2 = urlObj.ContainsKey("url") ? urlObj.GetNamedString("url", "") : "";
                        if (type == "placeholder") placeholder = url2;
                        else if (type == "full") full = url2;
                    }

                    string chosen = placeholder ?? full;
                    if (string.IsNullOrEmpty(chosen)) continue;

                    var info = new PoiPhotoInfo { UrlTemplate = chosen };
                    if (media.ContainsKey("authorName")) info.AuthorName = media.GetNamedString("authorName", "");
                    if (media.ContainsKey("date")) info.DateTaken = media.GetNamedString("date", "");
                    if (media.ContainsKey("viewCount")) info.ViewCount = (int)media.GetNamedNumber("viewCount", 0);
                    if (media.ContainsKey("likes") && media.GetNamedValue("likes").ValueType == JsonValueType.Object)
                    {
                        JsonObject likes = media.GetNamedObject("likes");
                        if (likes.ContainsKey("count")) info.LikeCount = (int)likes.GetNamedNumber("count", 0);
                    }
                    result.Add(info);
                }
            }
            catch
            {
                // Malformed/unexpected JSON shape - graceful miss, same as a network failure.
                return new List<PoiPhotoInfo>();
            }

            return result;
        }
    }
}
