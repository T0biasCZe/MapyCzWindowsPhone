using System;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Windows.Web.Http;
using Windows.Web.Http.Headers;
using MapRender.Poi;
using MapyCzWpClientRT.Core;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>
    /// PHONE-POI-PLAN Stage 1 - thin synchronous wrapper over Windows.Web.Http.HttpClient,
    /// originally built for the /poiagg endpoint family (lookupbox, poiicons, icon PNG GET) - the
    /// phone app's first-ever network capability, but not a first-ever ATTEMPT: request-building
    /// here matches SpikePageRT.xaml.cs's own S1_Network spike exactly, which already confirmed
    /// all three round trips work end to end on real WP8.1/WinRT (Windows.Web.Http is used
    /// natively there, not through a bridge) - this class just gives that already-proven
    /// mechanism a permanent, reusable home instead of a one-off spike button's Click handler.
    ///
    /// Named generically (not PoiHttpClient, its original name) because GetBytes' plain, no-
    /// special-headers GET is also exactly what RTTileStore's live tile/terrain fetches need
    /// against vectmap.mapy.cz (confirmed via curl: unlike api.mapy.com's media gateway, that
    /// host checks no Referer/Origin/API key at all) - one shared HttpClient for every one of
    /// this app's mapy.cz/mapy.com calls, not a per-feature client each.
    ///
    /// One static, app-lifetime HttpClient instance - matches D2DDeviceHost/HillshadeGpuHost's own
    /// static-singleton discipline for other app-lifetime resources (see either class's doc
    /// comment for the fuller "why static" reasoning); HttpClient is explicitly meant to be reused
    /// across requests (connection pooling), so disposing/recreating one per call would be needless
    /// churn on top of being the wrong pattern.
    ///
    /// Every method blocks synchronously on its own WinRT async call - same convention
    /// RTTileStore.ReadFile/DiskTileCache already use throughout this codebase (see either's own
    /// doc comment). Callers are always already off the UI thread (via IBackgroundRunner.Run,
    /// which this app's threading rule requires for every network/disk body), so this keeps call
    /// sites plain-Action-simple instead of threading async/await through code that doesn't
    /// otherwise use it.
    ///
    /// Every method degrades to null on ANY failure (timeout, non-success status, no connectivity,
    /// a malformed response) - same graceful-miss contract every other network/disk lookup in this
    /// codebase already has (ITileStore misses, DiskTileCache misses). Callers treat a miss as
    /// "nothing to show yet, try again when this block is next wanted" - never a hard error, and
    /// never something that needs surfacing to the user for a decorative overlay layer like POI.
    /// </summary>
    public static class MapyHttpClient
    {
        private static readonly object _lock = new object();
        private static HttpClient _client;

        private static HttpClient Client
        {
            get
            {
                lock (_lock)
                {
                    if (_client == null)
                    {
                        _client = new HttpClient();
                        _client.DefaultRequestHeaders.UserAgent.ParseAdd("MapyCzWpClientRT/1.0");
                    }
                    return _client;
                }
            }
        }

        /// <summary>Every failure path below (a caught exception OR a non-success HTTP status)
        /// logs through here before returning null - previously silent, which made a burst of
        /// "Exception thrown: AggregateException" first-chance notices in the debugger
        /// impossible to distinguish from a real problem. Debug.WriteLine with a bracketed tag,
        /// same convention PhoneServices' ILog implementation and SpikePageRT's own Log() already
        /// use - this class has no IModuleContext to log through (it's a shared static utility,
        /// not a module), so it goes straight to Debug.WriteLine like HillshadeGpuHost/
        /// RendererModule's own non-module init-failure logging already does.</summary>
        private static void LogFailure(string method, string url, string reason)
        {
            System.Diagnostics.Debug.WriteLine("[MapyHttp] " + method + " failed for " + url + " - " + reason);
        }

        /// <summary>Host of the proxied request, for the log line - just the host, since the full
        /// proxy URL carries the whole url-encoded upstream URL inside it and is unreadable.
        /// Falls back to the raw string if it somehow won't parse (a mistyped proxy URL in
        /// Settings is exactly the case worth seeing verbatim).</summary>
        private static string ProxyHostOf(string requestUrl)
        {
            Uri uri;
            return Uri.TryCreate(requestUrl, UriKind.Absolute, out uri) ? uri.Host : requestUrl;
        }

        /// <summary>Turns a caught exception into something diagnostically useful.
        ///
        /// Every call here blocks on .AsTask().Result, which wraps whatever really went wrong in
        /// an AggregateException whose own Message is the famously useless "One or more errors
        /// occurred." - the first version of this logging printed exactly that and told us
        /// nothing. So: unwrap to the innermost real exception, and include the HResult, which
        /// for WinRT networking is the part that actually identifies the failure
        /// (0x80072EE7 name-not-resolved, 0x80072EFD cannot-connect, 0x80072EE2 timeout,
        /// 0x80072F78 malformed response, ...).</summary>
        private static string Describe(Exception ex)
        {
            Exception inner = ex;
            var aggregate = ex as AggregateException;
            if (aggregate != null)
            {
                var flattened = aggregate.Flatten();
                if (flattened.InnerException != null) inner = flattened.InnerException;
            }
            while (inner.InnerException != null) inner = inner.InnerException;

            return inner.GetType().Name + ": " + inner.Message +
                   " (HResult 0x" + inner.HResult.ToString("X8") + ")";
        }

        /// <summary>POSTs an FRPC request body (a lookupbox or poiicons call, both built by
        /// MapRender.Poi's own protocol classes) and returns the raw response bytes, or null on
        /// any failure. Content-Type AND Accept both set to PoiAggProtocol.ContentType - the
        /// Accept header is mandatory (see SpikePageRT.xaml.cs's own S1_Network comment on this -
        /// carried over unchanged since that's what the real device run actually needed).</summary>
        public static byte[] PostFrpc(string endpointUrl, byte[] requestBody)
        {
            try
            {
                using (var msg = new HttpRequestMessage(HttpMethod.Post, new Uri(endpointUrl)))
                {
                    msg.Content = new HttpBufferContent(requestBody.AsBuffer());
                    msg.Content.Headers.ContentType = new HttpMediaTypeHeaderValue(PoiAggProtocol.ContentType);
                    msg.Headers.Accept.ParseAdd(PoiAggProtocol.ContentType);
                    using (var response = Client.SendRequestAsync(msg).AsTask().Result)
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            LogFailure("PostFrpc", endpointUrl, "HTTP " + (int)response.StatusCode);
                            return null;
                        }
                        return response.Content.ReadAsBufferAsync().AsTask().Result.ToArray();
                    }
                }
            }
            catch (Exception ex)
            {
                LogFailure("PostFrpc", endpointUrl, Describe(ex));
                return null;
            }
        }

        /// <summary>GETs raw bytes (an icon PNG, or - since RTTileStore's live tile/terrain
        /// fetches were added - a .br4 vector tile or terrain-v1 elevation PNG) from an arbitrary
        /// URL - same graceful-miss contract as PostFrpc.</summary>
        public static byte[] GetBytes(string url)
        {
            // Routed through the user's proxy when one is configured, unchanged otherwise - see
            // Core/ProxySettings.cs for why this device needs that option at all (it cannot
            // complete a TLS handshake with vectmap.mapy.cz). Applied here rather than at each
            // call site so every GET - tiles, terrain, raster backgrounds, POI icons - benefits
            // from one decision. PostFrpc/GetMediaBytes deliberately stay direct: they target
            // mapy.com/api.mapy.com, which this phone reaches fine, and GetMediaBytes' auth
            // headers would have to be forwarded by the proxy to work.
            // The built-in TLS (Platform/BuiltInTls.cs) takes the hosts schannel cannot reach when the Settings switch is on. A complete HTTP answer ends
            // the matter (a 404 is a 404); only a transport failure falls through to the proxy / the system stack below.
            if (ProxySettings.LoadBuiltInTls() && BuiltInTls.Handles(url))
            {
                byte[] body; int status;
                if (BuiltInTls.TryGet(url, out body, out status))
                {
                    if (body != null) return body;
                    LogFailure("GetBytes", url + " (built-in TLS)", "HTTP " + status);
                    return null;
                }
            }

            string requestUrl = ProxySettings.Apply(url);

            // Says which PATH the request actually took. The first version logged only the
            // upstream URL for readability, which made "is my proxy setting even being used?"
            // impossible to answer from the log - the line looked identical either way. The
            // upstream URL still leads (it's the useful part: which tile failed), with the proxy
            // host appended rather than the whole url-encoded proxy URL, which would be unreadable.
            string via = requestUrl == url ? " (direct)" : " (via proxy " + ProxyHostOf(requestUrl) + ")";

            try
            {
                // SendRequestAsync, not the shorter GetBufferAsync: that convenience method
                // THROWS on a non-success status, so a plain 404 came back indistinguishable
                // from "no connectivity" - both just an opaque AggregateException. Checking the
                // status explicitly is what makes "HTTP 404" vs a real transport HResult legible
                // in the log.
                using (var msg = new HttpRequestMessage(HttpMethod.Get, new Uri(requestUrl)))
                using (var response = Client.SendRequestAsync(msg).AsTask().Result)
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        // Log the UPSTREAM url, not the proxied one - a wrapped, url-encoded
                        // proxy URL is unreadable in a log, and which tile failed is the useful
                        // part either way.
                        LogFailure("GetBytes", url + via, "HTTP " + (int)response.StatusCode);
                        return null;
                    }
                    return response.Content.ReadAsBufferAsync().AsTask().Result.ToArray();
                }
            }
            catch (Exception ex)
            {
                LogFailure("GetBytes", url + via, Describe(ex));
                return null;
            }
        }

        private static readonly object _apiKeyLock = new object();
        private static string _cachedMediaApiKey;
        private static bool _mediaApiKeyFetchAttempted;

        /// <summary>Fetches mapy.com's own homepage HTML and pulls "mapiKey" out of its inline
        /// bootstrap JSON, rather than hardcoding one captured value - traced through userweb.js:
        /// every one of mapy.com's own api.mapy.com calls (photo gallery, reviews, opening-hours
        /// menu, static map thumbnails) reads the same PI.mapiKey, and PI itself is never
        /// assigned anywhere INSIDE the JS bundle - it's injected by the server into the page
        /// HTML before the bundle even runs. Confirmed via a completely anonymous, cookie-less
        /// fetch of TWO different mapy.com pages, both returning the identical value a real
        /// logged-in browser session also had - this is a public, site-wide value, not tied to
        /// any one visitor's account, so fetching it fresh here (instead of embedding the one
        /// value captured on 2026-09-04) means this never goes stale even if mapy.com starts
        /// varying it later.
        ///
        /// Cached for the app's lifetime once resolved - same "startup-once, rarely-changing"
        /// contract PoiIconCatalog's own catalog fetch already uses. A failed fetch/extraction is
        /// NOT retried within the same session (nothing here is worth hammering mapy.com's
        /// homepage over) - GetMediaBytes below just sends the request without the header in
        /// that case, which fails the exact same way this whole thing failed before it existed.</summary>
        private static string GetMediaApiKey()
        {
            lock (_apiKeyLock)
            {
                if (_cachedMediaApiKey != null || _mediaApiKeyFetchAttempted) return _cachedMediaApiKey;
                _mediaApiKeyFetchAttempted = true;

                try
                {
                    byte[] html = Client.GetBufferAsync(new Uri("https://mapy.com/")).AsTask().Result.ToArray();
                    if (html == null) return null;
                    string text = Encoding.UTF8.GetString(html, 0, html.Length);

                    const string marker = "\"mapiKey\":\"";
                    int start = text.IndexOf(marker, StringComparison.Ordinal);
                    if (start < 0) return null;
                    start += marker.Length;
                    int end = text.IndexOf('"', start);
                    if (end < 0) return null;

                    _cachedMediaApiKey = text.Substring(start, end - start);
                }
                catch (Exception ex)
                {
                    // Graceful miss - _cachedMediaApiKey stays null.
                    LogFailure("GetMediaApiKey", "https://mapy.com/", Describe(ex));
                }

                return _cachedMediaApiKey;
            }
        }

        /// <summary>GETs raw bytes from api.mapy.com's /szn/v1/media/... gateway specifically -
        /// unlike GetBytes (used for icon PNGs on the same host, which needs none of this), this
        /// route 401s without an X-Mapy-Api-Key header and still 403s with the key alone, no
        /// Referer - see GetMediaApiKey's own doc comment for where the key comes from. Same
        /// graceful-miss contract as every other method here (null on any failure, including a
        /// non-success status, or a key that couldn't be resolved at all).</summary>
        public static byte[] GetMediaBytes(string url)
        {
            try
            {
                string apiKey = GetMediaApiKey();
                using (var msg = new HttpRequestMessage(HttpMethod.Get, new Uri(url)))
                {
                    msg.Headers.Referer = new Uri("https://mapy.com/");
                    msg.Headers.Append("Origin", "https://mapy.com");
                    if (!string.IsNullOrEmpty(apiKey)) msg.Headers.Append("X-Mapy-Api-Key", apiKey);
                    using (var response = Client.SendRequestAsync(msg).AsTask().Result)
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            LogFailure("GetMediaBytes", url, "HTTP " + (int)response.StatusCode +
                                (string.IsNullOrEmpty(apiKey) ? " (no api key resolved)" : ""));
                            return null;
                        }
                        return response.Content.ReadAsBufferAsync().AsTask().Result.ToArray();
                    }
                }
            }
            catch (Exception ex)
            {
                LogFailure("GetMediaBytes", url, Describe(ex));
                return null;
            }
        }
    }
}
