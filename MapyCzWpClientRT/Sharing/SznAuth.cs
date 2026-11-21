using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;
using Windows.Storage.Streams;
using Windows.Web.Http;
using Windows.Web.Http.Filters;

namespace MapyCzWpClientRT.Sharing
{
    internal sealed class LoginOutcome
    {
        public bool Ok;
        /// <summary>bad-credentials | unsupported | network | server. UI turns it into text.</summary>
        public string Error;
        public string Detail;
    }

    /// <summary>One HttpClient per process (connections are reused: a new TLS handshake costs ~0.6 s of the background task's 2 s CPU quota).</summary>
    internal static class SharingHttp
    {
        private static HttpClient _client;
        private static readonly object _lock = new object();

        public const string UserAgent = "Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 Chrome/120 Mobile Safari/537.36";

        public static HttpClient Client
        {
            get
            {
                lock (_lock)
                {
                    if (_client == null)
                    {
                        _client = new HttpClient();
                        try { _client.DefaultRequestHeaders.Append("User-Agent", UserAgent); } catch (Exception) { }
                    }
                    return _client;
                }
            }
        }

        public static string Describe(Exception ex)
        {
            Exception e = ex;
            while (e.InnerException != null) e = e.InnerException;
            return e.GetType().Name + " 0x" + e.HResult.ToString("X8") + ": " + e.Message;
        }
    }

    /// <summary>
    /// Seznam account login (OAuth2 authorization code + PKCE, the official Mapy.com Android client id) done with plain HTTP calls instead of the
    /// browser page, plus the lazy token refresh. Protocol: br4-research/PHONE-LOCATION-SHARING-FORMAT.md sections 2 and 6.
    /// Shared (linked file) by the app and the background task.
    /// </summary>
    internal static class SznAuth
    {
        private const string ClientId = "4a7b6634de9fb1d3ba636053b3834be23fc2b283c69345f7";
        private const string Redirect = "sznmapy://szn.auth.login/result";
        private const string Scope = "r:mapy,r:firmy,rus-login,r:adminfirmy,r:cmp,r:ucet,mobileapps";
        private const string LoginApi = "https://login.seznam.cz/api/v1";
        private const string TokenUrl = "https://ucet.seznam.cz/api/v1/oauth/token";

        /// <summary>Refresh when the access token has less than this left.</summary>
        private const long RefreshMarginMs = 2 * 60 * 1000;

        public static async Task<LoginOutcome> LoginAsync(string username, string password)
        {
            string step = "init";
            try
            {
                HttpClient http = SharingHttp.Client;

                // PKCE
                string verifier = Base64Url(CryptographicBuffer.GenerateRandom(32));
                HashAlgorithmProvider sha = HashAlgorithmProvider.OpenAlgorithm(HashAlgorithmNames.Sha256);
                IBuffer hash = sha.HashData(CryptographicBuffer.ConvertStringToBinary(verifier, BinaryStringEncoding.Utf8));
                string challenge = Base64Url(hash);
                string state = Guid.NewGuid().ToString("N");

                // 1. the authorize page: only to start the server-side OAuth session (cookies)
                step = "authorize";
                string authUrl = "https://ucet.seznam.cz/api/v1/oauth/auth?lang=cs&response_type=code&relogin=1&scope=" + Uri.EscapeDataString(Scope).Replace("%2C", ",") +
                                 "&client_id=" + ClientId + "&state=" + state + "&redirect_uri=" + Uri.EscapeDataString(Redirect) +
                                 "&username=&title=&source=&source-component=&code_challenge=" + challenge;
                using (HttpResponseMessage page = await http.GetAsync(new Uri(authUrl)))
                {
                    if (!page.IsSuccessStatusCode) return Fail("server", "authorize HTTP " + (int)page.StatusCode);
                }

                // 2. password
                step = "password";
                var pw = new JsonObject();
                pw["username"] = JsonValue.CreateStringValue(username);
                pw["password"] = JsonValue.CreateStringValue(password);
                Reply r = await PostJson(http, LoginApi + "/auth/password", pw.Stringify());
                if (r.Status != 200 || r.Json == null || !r.Json.ContainsKey("token"))
                {
                    // Wrong password / unknown account / captcha / 2FA: the page shows its own message; we show the HTTP status and the server text.
                    return Fail(r.Status == 400 || r.Status == 401 || r.Status == 403 || r.Status == 404 ? "bad-credentials" : "unsupported", "HTTP " + r.Status + " " + Trim(r.Body));
                }
                string token = r.Json.GetNamedString("token");

                // 3. session
                step = "session";
                var se = new JsonObject();
                se["token"] = JsonValue.CreateStringValue(token);
                se["client_id"] = JsonValue.CreateStringValue(ClientId);
                r = await PostJson(http, LoginApi + "/session", se.Stringify());
                if (r.Status != 200 || r.Json == null) return Fail("unsupported", "session HTTP " + r.Status + " " + Trim(r.Body));
                string uid = JsonText(r.Json, "uid");
                if (string.IsNullOrEmpty(uid)) return Fail("unsupported", "session without uid");
                if (r.Json.ContainsKey("weak_password") && JsonBool(r.Json, "weak_password")) return Fail("unsupported", "weak password: the account asks for a password change");

                // 4. consent state, then the grant (authorization code)
                step = "grant";
                using (HttpRequestMessage g = new HttpRequestMessage(HttpMethod.Get, new Uri(LoginApi + "/oauth/grant?client_id=" + ClientId + "&uid=" + uid)))
                {
                    g.Headers.Accept.ParseAdd("application/json");
                    using (HttpResponseMessage gr = await http.SendRequestAsync(g))
                    {
                        string gb = await gr.Content.ReadAsStringAsync();
                        if (!gr.IsSuccessStatusCode) return Fail("unsupported", "grant HTTP " + (int)gr.StatusCode + " " + Trim(gb));
                        JsonObject gj;
                        if (JsonObject.TryParse(gb, out gj) && JsonBool(gj, "consent")) return Fail("unsupported", "the account must first approve the Mapy.com application in a browser");
                    }
                }
                var gp = new JsonObject();
                gp["client_id"] = JsonValue.CreateStringValue(ClientId);
                gp["redirect_uri"] = JsonValue.CreateStringValue(Redirect);
                gp["code_challenge"] = JsonValue.CreateStringValue(challenge);
                gp["scope"] = JsonValue.CreateStringValue(Scope);
                r = await PostJson(http, LoginApi + "/oauth/grant?uid=" + uid, gp.Stringify());
                if (r.Status != 200 || r.Json == null || !r.Json.ContainsKey("authorization_code")) return Fail("unsupported", "grant POST HTTP " + r.Status + " " + Trim(r.Body));
                string code = r.Json.GetNamedString("authorization_code");

                // 5. code -> tokens
                step = "token";
                var form = new Dictionary<string, string>
                {
                    { "grant_type", "authorization_code" }, { "code", code }, { "client_id", ClientId },
                    { "redirect_uri", Redirect }, { "code_verifier", verifier },
                };
                TokenSet t = await TokenRequest(http, form, username);
                if (t == null) return Fail("server", "token exchange failed: " + LastTokenError);
                AccountStore.Save(t);
                DropLoginCookies();
                return new LoginOutcome { Ok = true };
            }
            catch (Exception ex)
            {
                return Fail("network", step + ": " + SharingHttp.Describe(ex));
            }
        }

        /// <summary>Last error text of a token request (for the UI / log).</summary>
        public static string LastTokenError = "";

        /// <summary>
        /// A usable access token, refreshing it first when it expires within two minutes (or <paramref name="force"/>). Null = not signed in or the
        /// refresh failed (<see cref="LastTokenError"/>); when the server says the refresh token is no longer valid the account is signed out locally.
        /// Lazy like the Android app: never a timer, at most one refresh per hour of activity.
        /// </summary>
        public static async Task<string> GetAccessTokenAsync(bool force)
        {
            TokenSet t = AccountStore.Load();
            if (t == null) { LastTokenError = "not signed in"; return null; }
            long now = NowMs();
            if (!force && !string.IsNullOrEmpty(t.Access) && t.ExpiresMs > now + RefreshMarginMs) return t.Access;

            try
            {
                var form = new Dictionary<string, string> { { "grant_type", "refresh_token" }, { "code", t.Refresh } };
                TokenSet n = await TokenRequest(SharingHttp.Client, form, t.AccountName);
                if (n != null) { AccountStore.Save(n); return n.Access; }

                // The other process (app <-> background task) may have refreshed in the meantime and rotated the refresh token: use its result.
                TokenSet again = AccountStore.Load();
                if (again != null && again.Refresh != t.Refresh && !string.IsNullOrEmpty(again.Access) && again.ExpiresMs > NowMs() + 30000) return again.Access;

                if (LastTokenErrorIsRejection) { AccountStore.Clear(); LastTokenError += " (signed out)"; }
                return null;
            }
            catch (Exception ex)
            {
                LastTokenError = SharingHttp.Describe(ex);
                return null;
            }
        }

        public static void SignOut()
        {
            AccountStore.Clear();
        }

        private static bool LastTokenErrorIsRejection;

        private static async Task<TokenSet> TokenRequest(HttpClient http, Dictionary<string, string> form, string accountName)
        {
            LastTokenErrorIsRejection = false;
            using (var req = new HttpRequestMessage(HttpMethod.Post, new Uri(TokenUrl)))
            {
                req.Content = new HttpFormUrlEncodedContent(form);
                req.Headers.Accept.ParseAdd("application/json");
                using (HttpResponseMessage resp = await http.SendRequestAsync(req))
                {
                    string body = await resp.Content.ReadAsStringAsync();
                    JsonObject j;
                    if (!resp.IsSuccessStatusCode || !JsonObject.TryParse(body, out j) || !j.ContainsKey("access_token"))
                    {
                        int s = (int)resp.StatusCode;
                        LastTokenError = "HTTP " + s + " " + Trim(body);
                        LastTokenErrorIsRejection = s == 400 || s == 401 || s == 403;
                        return null;
                    }
                    double expiresIn = j.ContainsKey("expires_in") ? j.GetNamedNumber("expires_in") : 3600;
                    string name = j.ContainsKey("account_name") && j["account_name"].ValueType == JsonValueType.String ? j.GetNamedString("account_name") : accountName;
                    return new TokenSet
                    {
                        Access = j.GetNamedString("access_token"),
                        Refresh = j.ContainsKey("refresh_token") ? j.GetNamedString("refresh_token") : (form.ContainsKey("code") && form["grant_type"] == "refresh_token" ? form["code"] : ""),
                        ExpiresMs = NowMs() + (long)(expiresIn * 1000),
                        AccountName = name,
                    };
                }
            }
        }

        // ---- helpers ----

        private struct Reply { public int Status; public string Body; public JsonObject Json; }

        private static async Task<Reply> PostJson(HttpClient http, string url, string json)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Post, new Uri(url)))
            {
                req.Content = new HttpStringContent(json, UnicodeEncoding.Utf8, "application/json");
                req.Headers.Accept.ParseAdd("application/json");
                try { req.Headers.Append("Origin", "https://login.seznam.cz"); req.Headers.Referer = new Uri("https://login.seznam.cz/"); } catch (Exception) { }
                using (HttpResponseMessage resp = await http.SendRequestAsync(req))
                {
                    string body = await resp.Content.ReadAsStringAsync();
                    JsonObject j;
                    JsonObject.TryParse(body, out j);
                    return new Reply { Status = (int)resp.StatusCode, Body = body, Json = j };
                }
            }
        }

        private static string JsonText(JsonObject j, string key)
        {
            if (!j.ContainsKey(key)) return null;
            IJsonValue v = j[key];
            if (v.ValueType == JsonValueType.String) return v.GetString();
            if (v.ValueType == JsonValueType.Number) return ((long)v.GetNumber()).ToString();
            return null;
        }

        private static bool JsonBool(JsonObject j, string key)
        {
            return j.ContainsKey(key) && j[key].ValueType == JsonValueType.Boolean && j.GetNamedBoolean(key);
        }

        private static string Trim(string s)
        {
            if (s == null) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length > 160 ? s.Substring(0, 160) : s;
        }

        private static LoginOutcome Fail(string error, string detail)
        {
            return new LoginOutcome { Ok = false, Error = error, Detail = detail };
        }

        private static string Base64Url(IBuffer b)
        {
            return CryptographicBuffer.EncodeToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        public static long NowMs()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        /// <summary>The login pages set session cookies in the shared cookie jar; they are of no use afterwards.</summary>
        private static void DropLoginCookies()
        {
            try
            {
                var filter = new HttpBaseProtocolFilter();
                foreach (string host in new[] { "https://login.seznam.cz/", "https://ucet.seznam.cz/" })
                    foreach (HttpCookie c in filter.CookieManager.GetCookies(new Uri(host))) filter.CookieManager.DeleteCookie(c);
            }
            catch (Exception) { }
        }
    }
}
