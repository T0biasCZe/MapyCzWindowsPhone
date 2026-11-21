using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using MapRender.Frpc;
using MapyCzWpClientRT.Sharing;
using Windows.Data.Json;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.Web.Http;
using Windows.Web.Http.Headers;

namespace MapyCzWpClientRT.Reviews
{
    /// <summary>A photo of a review (gallery item). Status: pending | approved | rejected.</summary>
    internal sealed class ReviewPhoto
    {
        public long MediaId;
        public string Status = "";
        public string UrlTemplate = "";

        /// <summary>CDN rendition of a given size (only a few sizes are served; 400 is always there).</summary>
        public string Thumb(int size)
        {
            string u = UrlTemplate ?? "";
            if (u.Length == 0) return null;
            if (u.StartsWith("//")) u = "https:" + u;
            string s = size.ToString(CultureInfo.InvariantCulture);
            if (u.Contains("{")) u = u.Replace("{width}", s).Replace("{height}", s).Replace("{w}", s).Replace("{h}", s);
            if (u.Contains("{")) { int q = u.IndexOf('?'); if (q > 0) u = u.Substring(0, q); u += "?fl=res," + s + "," + s + ",1"; }
            return u;
        }
    }

    /// <summary>One review of mine (list item or own_review of a place). Rating is 20..100 (stars * 20).</summary>
    internal sealed class ReviewItem
    {
        public long Id;
        public string State = "";           // new | waiting | ok | rejected | manual | deleted | hidden
        public string RejectReason = "";
        public bool EnableEdit = true;
        public int Rating;
        public string Text = "";
        public string PlaceSource = "";
        public long PlaceId;
        public string PlaceTitle = "";
        public string PlaceAddress = "";
        public List<ReviewPhoto> Photos = new List<ReviewPhoto>();
        public bool PhotoIdsUnknown;        // a gallery item without a readable id: do not rewrite media_ids on save
    }

    internal sealed class MyReviewsPage
    {
        public int Total, TotalAll, TotalOk, TotalRejected;
        public List<ReviewItem> Items = new List<ReviewItem>();
    }

    internal sealed class MyDashboard
    {
        public string UserPublicId = "";
        public int ReviewsAll, ReviewsRejected, PhotoCount, PhotoVisits, PhotoLikes, ProposalCount, NewProposalCount;
    }

    /// <summary>A photo uploaded on its own (Moje fotky).</summary>
    internal sealed class MyPhoto
    {
        public long Id;
        public string Name = "";
        public string Thumb = "";
        public string Original = "";
        public string Status = "";
        public bool Approved;
        public int Width, Height;
    }

    /// <summary>
    /// Reviews, review photos, "my reviews" and "my photos" on pro.mapy.com, authenticated by Cookie ds=&lt;OAuth access token&gt; (same token as share-position).
    /// Everything here was verified live, see br4-research/PHONE-REVIEWS-AND-PHOTOS-FORMAT.md.
    /// </summary>
    internal static class ReviewsApi
    {
        private const string Base = "https://pro.mapy.com/";
        public const string ReviewSource = "mapy-aplikace";
        public const int MinWidth = 800, MinHeight = 600, MaxPhotos = 20, MaxText = 2500;

        private static string _publicId;

        // ---------- transport ----------

        private static async Task<ApiResponse> CallAsync(HttpMethod method, string path, Func<Task<IHttpContent>> content, string accept)
        {
            string token = await SznAuth.GetAccessTokenAsync(false);
            if (token == null) return new ApiResponse { Error = "not signed in: " + SznAuth.LastTokenError };
            ApiResponse r = await SendOnce(method, path, content, accept, token);
            if (r.Status == 401 || r.Status == 403)
            {
                token = await SznAuth.GetAccessTokenAsync(true);
                if (token == null) return new ApiResponse { Status = r.Status, Body = r.Body, Error = "token refresh failed: " + SznAuth.LastTokenError };
                r = await SendOnce(method, path, content, accept, token);
            }
            return r;
        }

        private static async Task<ApiResponse> SendOnce(HttpMethod method, string path, Func<Task<IHttpContent>> content, string accept, string token)
        {
            try
            {
                using (var req = new HttpRequestMessage(method, new Uri(Base + path)))
                {
                    req.Headers.Accept.ParseAdd(accept);
                    req.Headers.Cookie.ParseAdd("ds=" + token);
                    if (content != null) req.Content = await content();
                    using (HttpResponseMessage resp = await SharingHttp.Client.SendRequestAsync(req))
                    {
                        if (accept == "application/x-frpc")
                        {
                            IBuffer buf = await resp.Content.ReadAsBufferAsync();
                            byte[] bytes = new byte[buf.Length];
                            Windows.Storage.Streams.DataReader.FromBuffer(buf).ReadBytes(bytes);
                            return new ApiResponse { Status = (int)resp.StatusCode, Body = bytes.Length + " bytes", Raw = bytes };
                        }
                        string text = await resp.Content.ReadAsStringAsync();
                        JsonObject j;
                        JsonObject.TryParse(text ?? "", out j);
                        return new ApiResponse { Status = (int)resp.StatusCode, Body = text ?? "", Json = j };
                    }
                }
            }
            catch (Exception ex)
            {
                return new ApiResponse { Error = SharingHttp.Describe(ex) };
            }
        }

        private static Task<ApiResponse> Json(HttpMethod method, string path, JsonObject body)
        {
            Func<Task<IHttpContent>> c = null;
            if (body != null)
            {
                string s = body.Stringify();
                c = () => Task.FromResult<IHttpContent>(new HttpStringContent(s, UnicodeEncoding.Utf8, "application/json"));
            }
            return CallAsync(method, path, c, "application/json");
        }

        // ---------- json helpers ----------

        private static string Str(JsonObject o, string key)
        {
            if (o == null || !o.ContainsKey(key)) return "";
            IJsonValue v = o.GetNamedValue(key);
            if (v.ValueType == JsonValueType.String) return v.GetString();
            if (v.ValueType == JsonValueType.Number) return ((long)v.GetNumber()).ToString(CultureInfo.InvariantCulture);
            return "";
        }

        private static double Num(JsonObject o, string key, double def)
        {
            if (o == null || !o.ContainsKey(key)) return def;
            IJsonValue v = o.GetNamedValue(key);
            if (v.ValueType == JsonValueType.Number) return v.GetNumber();
            double d;
            if (v.ValueType == JsonValueType.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
            return def;
        }

        private static bool Bool(JsonObject o, string key, bool def)
        {
            if (o == null || !o.ContainsKey(key)) return def;
            IJsonValue v = o.GetNamedValue(key);
            return v.ValueType == JsonValueType.Boolean ? v.GetBoolean() : def;
        }

        private static JsonObject Obj(JsonObject o, string key)
        {
            if (o == null || !o.ContainsKey(key)) return null;
            IJsonValue v = o.GetNamedValue(key);
            return v.ValueType == JsonValueType.Object ? v.GetObject() : null;
        }

        private static JsonArray Arr(JsonObject o, string key)
        {
            if (o == null || !o.ContainsKey(key)) return null;
            IJsonValue v = o.GetNamedValue(key);
            return v.ValueType == JsonValueType.Array ? v.GetArray() : null;
        }

        // ---------- parsing ----------

        public static ReviewItem ParseReview(JsonObject r)
        {
            if (r == null) return null;
            var it = new ReviewItem
            {
                Id = (long)Num(r, "id", 0),
                State = Str(r, "state"),
                RejectReason = Str(r, "rejectReason"),
                EnableEdit = Bool(r, "enableEdit", true),
                Rating = (int)Num(r, "rating", 0),
                Text = Str(r, "text"),
            };
            JsonObject place = Obj(r, "description");
            if (place != null)
            {
                it.PlaceSource = Str(place, "source");
                it.PlaceId = (long)Num(place, "id", 0);
                it.PlaceTitle = Str(place, "title");
                it.PlaceAddress = Str(place, "address");
            }
            if (it.PlaceId == 0)
            {
                JsonObject d = Obj(r, "review_poi") ?? Obj(r, "detail_poi");
                if (d != null) { it.PlaceSource = Str(d, "source"); it.PlaceId = (long)Num(d, "id", 0); }
            }
            JsonArray g = Arr(r, "gallery");
            if (g != null)
            {
                foreach (IJsonValue gv in g)
                {
                    if (gv.ValueType != JsonValueType.Object) continue;
                    JsonObject p = gv.GetObject();
                    long id = (long)Num(p, "mediaId", Num(p, "media_id", Num(p, "id", 0)));
                    if (id == 0) it.PhotoIdsUnknown = true;
                    var ph = new ReviewPhoto { MediaId = id, Status = Str(p, "status") };
                    JsonObject urls = Obj(p, "urls");
                    if (urls != null) ph.UrlTemplate = Str(urls, "default");
                    if (ph.UrlTemplate.Length == 0) ph.UrlTemplate = Str(p, "src");
                    it.Photos.Add(ph);
                }
            }
            return it;
        }

        // ---------- dashboard / identity ----------

        /// <summary>Moje Mapy front page: counters and the public user id (the "01-..." id the other calls need).</summary>
        public static async Task<MyDashboard> GetDashboardAsync()
        {
            ApiResponse r = await Json(HttpMethod.Get, "mymaps/v1/dashboard/me", null);
            if (!r.Ok || r.Json == null) return null;
            JsonObject d = Obj(r.Json, "data");
            if (d == null) return null;
            var m = new MyDashboard();
            JsonObject u = Obj(d, "user");
            if (u != null) m.UserPublicId = Str(u, "userPublicId");
            JsonObject sr = Obj(d, "saved_reviews");
            if (sr != null)
            {
                JsonObject rc = Obj(sr, "reviewCounts");
                m.ReviewsAll = (int)Num(rc, "all", Num(sr, "reviewsCount", 0));
                m.ReviewsRejected = (int)Num(rc, "rejected", 0);
            }
            JsonObject up = Obj(d, "uploaded_photos");
            if (up != null) { m.PhotoCount = (int)Num(up, "totalCount", 0); m.PhotoVisits = (int)Num(up, "totalVisits", 0); m.PhotoLikes = (int)Num(up, "totalLikes", 0); }
            JsonObject rp = Obj(d, "reviews_proposal");
            if (rp != null) { m.ProposalCount = (int)Num(rp, "proposalCount", 0); m.NewProposalCount = (int)Num(rp, "newProposalCount", 0); }
            if (m.UserPublicId.Length > 0) _publicId = m.UserPublicId;
            return m;
        }

        private static async Task<string> PublicIdAsync()
        {
            if (!string.IsNullOrEmpty(_publicId)) return _publicId;
            MyDashboard d = await GetDashboardAsync();
            return d == null ? null : d.UserPublicId;
        }

        /// <summary>Forget the cached id (sign-out / another account).</summary>
        public static void Reset() { _publicId = null; }

        // ---------- reviews ----------

        /// <summary>My review of one place, or null (none / error; err gets the HTTP text on error).</summary>
        public static async Task<ReviewItem> GetOwnReviewAsync(string source, long poiId)
        {
            ApiResponse r = await Json(HttpMethod.Get, "reviews/v1/review/poi/" + Uri.EscapeDataString(source) + "/" + poiId + "?offset=0&limit=1&lang=cs", null);
            if (!r.Ok || r.Json == null) return null;
            ReviewItem it = ParseReview(Obj(r.Json, "own_review"));
            if (it == null || it.Id == 0) return null;
            if (it.PlaceId == 0) { it.PlaceSource = source; it.PlaceId = poiId; }
            return it;
        }

        /// <summary>Create or update (the same upsert call). mediaIds = the complete wanted list of photos, null = leave the photos out of the request.</summary>
        public static async Task<ApiResponse> SaveReviewAsync(string source, long poiId, int stars, string text, IList<long> mediaIds)
        {
            var b = new JsonObject();
            b["source"] = JsonValue.CreateStringValue(source);
            b["poi_id"] = JsonValue.CreateNumberValue(poiId);
            b["rating"] = JsonValue.CreateNumberValue(stars * 20);
            b["review_source"] = JsonValue.CreateStringValue(ReviewSource);
            b["text"] = JsonValue.CreateStringValue(text ?? "");
            b["structured_rating"] = new JsonArray();
            if (mediaIds != null)
            {
                var a = new JsonArray();
                foreach (long id in mediaIds) a.Add(JsonValue.CreateNumberValue(id));
                b["media_ids"] = a;
            }
            return await Json(HttpMethod.Post, "reviews/v1/review?lang=cs", b);
        }

        public static ReviewItem ParseSaved(ApiResponse r)
        {
            return r == null || r.Json == null ? null : ParseReview(Obj(r.Json, "review"));
        }

        public static Task<ApiResponse> DeleteReviewAsync(long reviewId)
        {
            return Json(HttpMethod.Delete, "reviews/v1/review/" + reviewId + "?lang=cs", new JsonObject());
        }

        public static async Task<MyReviewsPage> ListMyReviewsAsync(int offset, int limit, bool rejectedOnly)
        {
            string id = await PublicIdAsync();
            if (id == null) return null;
            ApiResponse r = await Json(HttpMethod.Get, "reviews/v1/review/user/" + id + "?offset=" + offset + "&limit=" + limit +
                "&order=latest&lang=cs&state=" + (rejectedOnly ? "rejected" : "all") + "&forceTranslation=true", null);
            if (!r.Ok || r.Json == null) return null;
            var p = new MyReviewsPage { Total = (int)Num(r.Json, "total", 0) };
            JsonObject t = Obj(r.Json, "totals");
            if (t != null) { p.TotalAll = (int)Num(t, "all", 0); p.TotalOk = (int)Num(t, "ok", 0); p.TotalRejected = (int)Num(t, "rejected", 0); }
            JsonArray a = Arr(r.Json, "reviews");
            if (a != null) foreach (IJsonValue v in a) if (v.ValueType == JsonValueType.Object) { ReviewItem it = ParseReview(v.GetObject()); if (it != null) p.Items.Add(it); }
            return p;
        }

        // ---------- photo upload ----------

        public static bool IsAllowedType(string contentType)
        {
            string t = (contentType ?? "").ToLowerInvariant();
            return t == "image/jpeg" || t == "image/pjpeg" || t == "image/png";
        }

        /// <summary>Raw PUT of the untouched file (no resize, no recompress); returns the mediaId or 0 (error gets the reason).</summary>
        public static async Task<KeyValuePair<long, string>> UploadPhotoAsync(StorageFile file)
        {
            string ct = file.ContentType;
            if (string.IsNullOrEmpty(ct)) ct = "image/jpeg";
            Func<Task<IHttpContent>> make = async () =>
            {
                IRandomAccessStream s = await file.OpenReadAsync();
                var c = new HttpStreamContent(s);
                c.Headers.ContentType = new HttpMediaTypeHeaderValue(ct);
                return c;
            };
            ApiResponse r = await CallAsync(HttpMethod.Put, "mediarpc/v1/reviews", make, "application/json");
            if (r.Ok && r.Json != null)
            {
                long id = (long)Num(r.Json, "mediaId", 0);
                if (id > 0) return new KeyValuePair<long, string>(id, null);
            }
            return new KeyValuePair<long, string>(0, r.Short + (r.Body.Length > 0 && r.Body.Length < 200 ? " " + r.Body : ""));
        }

        // ---------- my photos ----------

        public static async Task<List<MyPhoto>> ListMyPhotosAsync(int offset, int limit)
        {
            string id = await PublicIdAsync();
            if (id == null) return null;
            string q = "{ gallery: getAuthorGallery(userPublicId: \"" + id + "\", sort: createDate, limit: " + limit + ", offset: " + offset +
                       ") { id name width height urls { url urlType } approved status } }";
            var b = new JsonObject();
            b["query"] = JsonValue.CreateStringValue(q);
            ApiResponse r = await Json(HttpMethod.Post, "mediaagg/gql", b);
            if (!r.Ok || r.Json == null) return null;
            JsonObject data = Obj(r.Json, "data");
            JsonArray a = Arr(data, "gallery");
            var list = new List<MyPhoto>();
            if (a == null) return list;
            foreach (IJsonValue v in a)
            {
                if (v.ValueType != JsonValueType.Object) continue;
                JsonObject o = v.GetObject();
                var p = new MyPhoto { Id = (long)Num(o, "id", 0), Name = Str(o, "name"), Status = Str(o, "status"), Approved = Bool(o, "approved", false), Width = (int)Num(o, "width", 0), Height = (int)Num(o, "height", 0) };
                JsonArray urls = Arr(o, "urls");
                if (urls != null)
                {
                    int i = 0;
                    foreach (IJsonValue uv in urls)
                    {
                        if (uv.ValueType == JsonValueType.Object) { string u = Str(uv.GetObject(), "url"); if (i == 0) p.Original = u; if (i == 1 || p.Thumb.Length == 0) p.Thumb = u; }
                        i++;
                    }
                }
                list.Add(p);
            }
            return list;
        }

        /// <summary>FRPC media.del (verified live: answers status 200 for an existing id, 404 "Media not found" for an unknown one).</summary>
        public static async Task<string> DeletePhotoAsync(long mediaId)
        {
            byte[] body = FrpcWriter.BuildCall("media.del", new object[] { mediaId });
            Func<Task<IHttpContent>> make = () =>
            {
                var c = new HttpBufferContent(Windows.Security.Cryptography.CryptographicBuffer.CreateFromByteArray(body));
                c.Headers.ContentType = new HttpMediaTypeHeaderValue("application/x-frpc");
                return Task.FromResult<IHttpContent>(c);
            };
            ApiResponse r = await CallAsync(HttpMethod.Post, "mediarpc/", make, "application/x-frpc");
            if (r.Raw == null) return r.Short;
            try
            {
                FrpcMessage msg = FrpcReader.Decode(r.Raw);
                var root = msg.Value as IDictionary<string, object>;
                object st;
                if (root != null && root.TryGetValue("status", out st) && Convert.ToInt64(st) == 200) return null;
                object sm;
                return root != null && root.TryGetValue("statusMessage", out sm) ? Convert.ToString(sm) : "unexpected answer";
            }
            catch (Exception ex) { return ex.GetType().Name; }
        }
    }
}
