using System;
using System.Globalization;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Storage.Streams;
using Windows.Web.Http;

namespace MapyCzWpClientRT.Sharing
{
    internal sealed class ApiResponse
    {
        public int Status;          // 0 = no HTTP answer (network error / no token)
        public string Body = "";
        public JsonObject Json;
        public byte[] Raw;          // binary answer (FRPC), only filled by ReviewsApi
        public string Error;        // network / auth problem text, null when the server answered
        public bool Ok { get { return Status >= 200 && Status < 300; } }
        /// <summary>Short text for logs and the UI status line.</summary>
        public string Short { get { return Status == 0 ? (Error ?? "no answer") : "HTTP " + Status; } }
    }

    /// <summary>
    /// The share-position REST service (https://pro.mapy.com/share-position/), authenticated by the cookie ds=&lt;OAuth access token&gt;.
    /// Every call refreshes the token lazily (SznAuth) and retries once on 401/403 with a forced refresh. Protocol: br4-research/PHONE-LOCATION-SHARING-FORMAT.md.
    /// Shared (linked file) by the app and the background task.
    /// </summary>
    internal static class SharePositionApi
    {
        private const string Base = "https://pro.mapy.com/share-position/";

        public static async Task<ApiResponse> CallAsync(HttpMethod method, string path, JsonObject body)
        {
            string token = await SznAuth.GetAccessTokenAsync(false);
            if (token == null) return new ApiResponse { Error = "not signed in: " + SznAuth.LastTokenError };
            ApiResponse r = await SendOnce(method, path, body, token);
            if (r.Status == 401 || r.Status == 403)
            {
                token = await SznAuth.GetAccessTokenAsync(true);
                if (token == null) return new ApiResponse { Status = r.Status, Body = r.Body, Error = "token refresh failed: " + SznAuth.LastTokenError };
                r = await SendOnce(method, path, body, token);
            }
            return r;
        }

        private static async Task<ApiResponse> SendOnce(HttpMethod method, string path, JsonObject body, string token)
        {
            try
            {
                using (var req = new HttpRequestMessage(method, new Uri(Base + path)))
                {
                    req.Headers.Accept.ParseAdd("application/json");
                    req.Headers.Cookie.ParseAdd("ds=" + token);
                    if (body != null) req.Content = new HttpStringContent(body.Stringify(), UnicodeEncoding.Utf8, "application/json");
                    using (HttpResponseMessage resp = await SharingHttp.Client.SendRequestAsync(req))
                    {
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

        /// <summary>JSON null (JsonValue.CreateNullValue is Windows 10 only).</summary>
        private static IJsonValue Null() { return JsonValue.Parse("null"); }

        // ---- time / models ----

        /// <summary>ISO-8601 with a mandatory offset, e.g. 2026-11-17T10:08:22+01:00.</summary>
        public static string Iso(DateTimeOffset t)
        {
            return t.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
        }

        public static JsonObject PositionJson(double lat, double lon, double accuracy, double? azimuth)
        {
            // Geocoordinate.Heading can be NaN (not null) while stationary; Stringify then writes a bare NaN, which is invalid JSON (server: 422 json_invalid).
            if (double.IsNaN(accuracy) || double.IsInfinity(accuracy)) accuracy = 0;
            if (azimuth.HasValue && (double.IsNaN(azimuth.Value) || double.IsInfinity(azimuth.Value) || azimuth.Value < 0)) azimuth = null;
            var p = new JsonObject();
            p["lon"] = JsonValue.CreateNumberValue(lon);
            p["lat"] = JsonValue.CreateNumberValue(lat);
            p["accuracy"] = JsonValue.CreateNumberValue(accuracy);
            p["azimuth"] = azimuth.HasValue ? JsonValue.CreateNumberValue(azimuth.Value) : Null();
            return p;
        }

        public static JsonObject DeviceInfoJson()
        {
            var d = new JsonObject();
            d["os"] = JsonValue.CreateStringValue("windows-phone-8.1");
            int battery = BatteryPercent();
            d["battery"] = battery >= 0 ? JsonValue.CreateNumberValue(battery) : Null();
            d["authorized"] = JsonValue.CreateBooleanValue(true);
            return d;
        }

        public static int BatteryPercent()
        {
            try { return Windows.Phone.Devices.Power.Battery.GetDefault().RemainingChargePercent; }
            catch (Exception) { return -1; }
        }

        public static string DeviceName()
        {
            try
            {
                string n = new Windows.Security.ExchangeActiveSyncProvisioning.EasClientDeviceInformation().FriendlyName;
                if (!string.IsNullOrWhiteSpace(n)) return n;
            }
            catch (Exception) { }
            return "Windows Phone";
        }

        /// <summary>The display name sent with a sharing: the part of the account e-mail before the @.</summary>
        public static string DisplayName()
        {
            string a = SharingSettings.AccountName ?? "";
            int at = a.IndexOf('@');
            return at > 0 ? a.Substring(0, at) : (a.Length > 0 ? a : "Windows Phone");
        }

        // ---- calls ----

        /// <summary>Creates a sharing: "device" (find phone, no expiry) or "generic" (link for other people, duration in HOURS, null = no limit).</summary>
        public static Task<ApiResponse> CreateSharingAsync(string type, int? durationHours, bool mutual, double lat, double lon, double accuracy, DateTimeOffset when)
        {
            var b = new JsonObject();
            b["deviceId"] = JsonValue.CreateStringValue(SharingSettings.DeviceId);
            b["deviceName"] = JsonValue.CreateStringValue(DeviceName());
            b["name"] = JsonValue.CreateStringValue(DisplayName());
            b["sharingType"] = JsonValue.CreateStringValue(type);
            b["deviceInfo"] = DeviceInfoJson();
            b["routeInfo"] = Null();
            b["routeParts"] = Null();
            b["routePartsHash"] = Null();
            var flags = new JsonArray();
            if (mutual) flags.Add(JsonValue.CreateStringValue("mutual_sharing"));
            b["flags"] = flags;
            b["duration"] = durationHours.HasValue ? JsonValue.CreateNumberValue(durationHours.Value) : Null();
            b["position"] = PositionJson(lat, lon, accuracy, null);
            b["positionTime"] = JsonValue.CreateStringValue(Iso(when));
            return CallAsync(HttpMethod.Post, "sharings", b);
        }

        /// <summary>One position for several sharings (all ids in one request).</summary>
        public static Task<ApiResponse> UploadAsync(System.Collections.Generic.IList<string> sharingIds, double lat, double lon, double accuracy, double? azimuth, DateTimeOffset when)
        {
            var b = new JsonObject();
            b["route"] = Null();
            b["routeParts"] = Null();
            b["routePartsHash"] = Null();
            b["position"] = PositionJson(lat, lon, accuracy, azimuth);
            b["positionTime"] = JsonValue.CreateStringValue(Iso(when));
            b["deviceInfo"] = DeviceInfoJson();
            var ids = new JsonArray();
            foreach (string id in sharingIds) ids.Add(JsonValue.CreateStringValue(id));
            b["sharing"] = ids;
            return CallAsync(HttpMethod.Post, "sharings/" + SharingSettings.DeviceId, b);
        }

        public static Task<ApiResponse> GetSubscriptionsAsync() { return CallAsync(HttpMethod.Get, "subscriptions/me", null); }
        public static Task<ApiResponse> GetCurrentAsync(string since)
        {
            return CallAsync(HttpMethod.Get, "subscriptions/me/current" + (string.IsNullOrEmpty(since) ? "" : "?since=" + Uri.EscapeDataString(since)), null);
        }
        public static Task<ApiResponse> GetInvitationsAsync() { return CallAsync(HttpMethod.Get, "invitations/me", null); }
        public static Task<ApiResponse> AcceptInvitationAsync(string invitationId) { return CallAsync(HttpMethod.Post, "invitations/" + invitationId, new JsonObject()); }
        public static Task<ApiResponse> DeleteSubscriptionAsync(string subscriptionId) { return CallAsync(HttpMethod.Delete, "subscriptions/" + subscriptionId, null); }

        public static Task<ApiResponse> SetShowOnMapAsync(string subscriptionId, bool show)
        {
            var b = new JsonObject();
            b["showOnMap"] = JsonValue.CreateBooleanValue(show);
            return CallAsync(HttpMethod.Post, "subscriptions/" + subscriptionId, b);
        }

        /// <summary>Stops (cancels) one of my sharings. Path verified live: DELETE sharings/{deviceId}/{sharingId} -> 200 "Delete done".</summary>
        public static Task<ApiResponse> StopSharingAsync(string sharingId)
        {
            return CallAsync(HttpMethod.Delete, "sharings/" + SharingSettings.DeviceId + "/" + sharingId, null);
        }
    }
}
