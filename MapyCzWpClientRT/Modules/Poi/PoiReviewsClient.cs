using System;
using System.Collections.Generic;
using System.Text;
using Windows.Data.Json;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Modules.Poi
{
    /// <summary>One individual review - see PoiReviewsClient's own doc comment.</summary>
    public sealed class PoiReviewInfo
    {
        /// <summary>0-100, same scale as PoiDetail.ReviewRatingPercent.</summary>
        public int Rating;
        /// <summary>Often empty - plenty of real reviews are a bare star rating with no written
        /// text, per br4-research/poidata/POI-DETAIL-PROTOCOL.md's own capture notes.</summary>
        public string Text;
        public string AuthorName;
        /// <summary>Just the date portion of the review's own ISO "updated" timestamp
        /// (yyyy-MM-dd) - good enough for display, no need to parse/format a full DateTime here.</summary>
        public string UpdatedDate;
    }

    /// <summary>
    /// PHONE-POI-PLAN "place page" follow-on - the REST (not FRPC) endpoint behind a place's
    /// individual reviews list (the detail/FRPC response's own "review" struct is aggregate-only
    /// - see PoiDetail.HasReview's own doc comment). Reverse-engineered capture + full writeup:
    /// br4-research/poidata/POI-DETAIL-PROTOCOL.md's "Reviews" section.
    /// </summary>
    public static class PoiReviewsClient
    {
        private const string BaseUrl = "https://mapy.com/api/reviews/v1/review/poi/";

        /// <summary>Plain REST GET + JSON, not FRPC. source/id are PoiPlacement.Source/Id, same
        /// "{source}/{id}" path convention as PoiPhotosClient. limit caps how many reviews come
        /// back (offset always 0 here - no "load more" paging in this app yet). Returns an empty
        /// list (never null) on any failure - same graceful-miss discipline as PoiPhotosClient.</summary>
        public static List<PoiReviewInfo> FetchReviews(string source, long id, int limit)
        {
            var result = new List<PoiReviewInfo>();

            string url = BaseUrl + Uri.EscapeDataString(source ?? "base") + "/" + id +
                "?offset=0&limit=" + limit + "&lang=cs&bestReviewsOnly=false&filterByLang=false&forceTranslation=true";
            byte[] bytes = MapyHttpClient.GetBytes(url);
            if (bytes == null) return result;

            try
            {
                string json = Encoding.UTF8.GetString(bytes, 0, bytes.Length);
                JsonObject root;
                if (!JsonObject.TryParse(json, out root)) return result;
                if (!root.ContainsKey("reviews")) return result;

                foreach (IJsonValue reviewValue in root.GetNamedArray("reviews"))
                {
                    if (reviewValue.ValueType != JsonValueType.Object) continue;
                    JsonObject r = reviewValue.GetObject();

                    var info = new PoiReviewInfo();
                    if (r.ContainsKey("rating")) info.Rating = (int)r.GetNamedNumber("rating", 0);
                    if (r.ContainsKey("text")) info.Text = r.GetNamedString("text", "");

                    if (r.ContainsKey("updated"))
                    {
                        string updated = r.GetNamedString("updated", "");
                        info.UpdatedDate = updated.Length >= 10 ? updated.Substring(0, 10) : updated;
                    }

                    if (r.ContainsKey("user") && r.GetNamedValue("user").ValueType == JsonValueType.Object)
                    {
                        JsonObject user = r.GetNamedObject("user");
                        if (user.ContainsKey("name")) info.AuthorName = user.GetNamedString("name", "");
                    }

                    result.Add(info);
                }
            }
            catch
            {
                return new List<PoiReviewInfo>();
            }

            return result;
        }
    }
}
