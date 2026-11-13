using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using MapRender.Frpc;
using MapRender.Poi;

namespace ParserTest.Poi {
    /// <summary>
    /// Sends a "lookupbox" FRPC call to mapy.com's /poiagg endpoint and parses the answer into
    /// a list of <see cref="PoiMarker"/>.
    ///
    /// This is mapy.com's own frontend's internal channel, not a published/keyed product API:
    /// - No official docs, no API key, may change without notice.
    /// - Protocol framing (FRPC) and field semantics (bbox-from-center math, mapsetId=3 for the
    ///   hiking layer) are verified against two independent real captures - see the "request"/
    ///   "response" and "poi1"/"poi1_response"/"poi2"/"poi2_response" fixture files.
    /// - Headers below (UA/Referer/Origin) mimic a real browser hitting mapy.com, matching what
    ///   the site's own JS sends, to avoid being rejected as an obviously non-browser client.
    /// </summary>
    public sealed class PoiAggClient : IDisposable {
        private const string DefaultEndpoint = "https://mapy.com/api/poiagg";
        private readonly HttpClient _http;
        private readonly string _endpoint;

        public PoiAggClient(string endpoint = DefaultEndpoint) {
            _endpoint = endpoint;
            _http = new HttpClient();

            _http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:128.0) Gecko/20100101 Firefox/128.0");
            _http.DefaultRequestHeaders.Accept.ParseAdd("application/x-frpc");
            _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("cs,sk;q=0.8,en;q=0.6");
            _http.DefaultRequestHeaders.Referrer = new Uri("https://mapy.com/");
            _http.DefaultRequestHeaders.Add("Origin", "https://mapy.com");
        }

        /// <summary>
        /// Fetches POI markers for the given area.
        /// </summary>
        /// <param name="box">WGS84 bounding box to query.</param>
        /// <param name="displayZoom">The map's current (uncorrected) zoom level - same number
        /// you'd show a user, e.g. TileMapControl's _zoomLevel. Internally corrected and also used
        /// to derive pixelSize unless options.PixelSize is set.</param>
        public async Task<PoiLookupResult> GetMarkersAsync(BoundingBox box, double displayZoom, PoiLookupOptions options = null) {
            options = options ?? new PoiLookupOptions();

            byte[] requestBytes = PoiAggProtocol.BuildLookupBox(box, displayZoom, options);
            byte[] responseBytes = await SendAsync(requestBytes).ConfigureAwait(false);
            return ParseLookupResponse(responseBytes);
        }

        /// <summary>
        /// Same as <see cref="GetMarkersAsync(BoundingBox,double,PoiLookupOptions)"/> but builds the
        /// bounding box itself from a map center + on-screen viewport size, exactly like mapy.com's
        /// own client does (map center +/- half the viewport, in Mercator pixel space at this zoom -
        /// see <see cref="BoundingBox.FromCenter"/>). This is what you want when driving it from
        /// TileMapControl: pass its current center lon/lat, _zoomLevel, and Viewport.ActualWidth/Height.
        /// </summary>
        public Task<PoiLookupResult> GetMarkersAsync(double centerLon, double centerLat, double displayZoom,
                double viewportWidthPx, double viewportHeightPx, PoiLookupOptions options = null) {
            BoundingBox box = BoundingBox.FromCenter(centerLon, centerLat, displayZoom, viewportWidthPx, viewportHeightPx);
            return GetMarkersAsync(box, displayZoom, options);
        }

        /// <summary>
        /// Fetches the typeId -> icon URL catalog. mapy.com's own client fetches this once
        /// (SMap.POIServer.FRPC.prototype.getPOIParams -> FRPC method "poiicons", empty args,
        /// same endpoint) and reuses it for every marker - do the same rather than re-fetching
        /// per lookupbox call.
        /// </summary>
        public async Task<PoiIconCatalog> GetIconCatalogAsync() {
            return PoiIconCatalog.Parse(await GetIconCatalogBytesAsync().ConfigureAwait(false));
        }

        /// <summary>The raw "poiicons" response, unparsed - what a disk cache should store, so a
        /// cached catalog replays through exactly the same parser as a live one.</summary>
        public async Task<byte[]> GetIconCatalogBytesAsync() {
            return await SendAsync(PoiIconCatalog.BuildRequest()).ConfigureAwait(false);
        }

        private async Task<byte[]> SendAsync(byte[] requestBytes) {
            using (var content = new ByteArrayContent(requestBytes)) {
                content.Headers.ContentType = new MediaTypeHeaderValue("application/x-frpc");
                using (HttpResponseMessage response = await _http.PostAsync(_endpoint, content).ConfigureAwait(false)) {
                    response.EnsureSuccessStatusCode();
                    return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>Parses a previously captured (offline) "poiicons" response.</summary>
        public static PoiIconCatalog ParseIconCatalog(byte[] data) {
            return PoiIconCatalog.Parse(data);
        }

        /// <summary>Parses a previously captured (offline) response - handy for testing against
        /// the "response" fixture without hitting the network.</summary>
        public static PoiLookupResult ParseLookupResponse(byte[] data) {
            return PoiAggProtocol.ParseLookupResponse(data);
        }

        /// <summary>See PoiAggProtocol.PixelSizeMeters - kept as a forwarder so existing callers
        /// and fixtures don't have to move.</summary>
        public static double PixelSizeMeters(double latitudeDegrees, double zoom) {
            return PoiAggProtocol.PixelSizeMeters(latitudeDegrees, zoom);
        }

        public void Dispose() {
            _http.Dispose();
        }
    }
}
