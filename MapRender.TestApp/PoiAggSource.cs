using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using MapRender.Poi;

namespace MapRender.TestApp
{
    /// <summary>
    /// The viewer's POI source: mapy.com's /poiagg "lookupbox" call, the same channel its own
    /// front end uses.
    ///
    /// This replaced a tile-based source that read poi/online/v7 .br4 files. Those decode
    /// correctly (PoiTileReader still does, and Br4Decoder's `poitest` exercises it) but this
    /// repo only holds a partial capture of them - grids 11, 14, 15, 17 and 18 - so at any other
    /// zoom the viewer had to substitute a neighbouring grid and showed the wrong POI density.
    /// lookupbox takes an arbitrary bounding box at an arbitrary zoom, so there is no gap and no
    /// substitution.
    ///
    /// Queried for a box padded well beyond the viewport, and re-queried only when the view
    /// leaves that box or the zoom changes - one network round trip per area, not per pan. Every
    /// response is cached to disk under the same %TEMP% root as the icons, so a revisit is
    /// instant and the tool works offline over ground it has already seen.
    /// </summary>
    public sealed class PoiAggSource
    {
        /// <summary>
        /// Overscan, in whole 256px tiles beyond the viewport on every side.
        ///
        /// The query box is snapped OUT to tile boundaries and then grown by this much, so it is
        /// a function of which tiles the view covers rather than of the exact centre. Two views a
        /// few pixels apart therefore produce the identical box, the identical cache key, and no
        /// network call at all - and panning back over ground already visited is a disk hit.
        ///
        /// An earlier version padded by a fraction of the viewport around the live centre. That
        /// still avoided a fetch per pan, but every box it did fetch was unique to the centre it
        /// was fetched at, so nothing was ever reusable: pan away and back and it fetched twice.
        /// </summary>
        private const int OverscanTiles = 2;

        private const int TileSizePixels = 256;

        private static readonly TimeSpan CacheMaxAge = TimeSpan.FromDays(7);

        private readonly string _cacheDir;
        private readonly HttpClient _http;
        private readonly object _gate = new object();

        private List<PoiPlacement> _placements = new List<PoiPlacement>();
        private BoundingBox _coveredBox;
        private int _coveredZoom = -1;
        private bool _fetching;
        private int _netFetches;
        private int _diskHits;

        public event Action PoisChanged;

        public PoiAggSource(string cacheDir = null)
        {
            _cacheDir = cacheDir ?? Path.Combine(Path.GetTempPath(), "HikeMapy", "poi", "lookupbox");
            _http = new HttpClient();
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:128.0) Gecko/20100101 Firefox/128.0");
            _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("cs,sk;q=0.8,en;q=0.6");
            _http.DefaultRequestHeaders.Referrer = new Uri("https://mapy.com/");
            _http.DefaultRequestHeaders.Add("Origin", "https://mapy.com");
        }

        public string LastError { get; private set; }

        public string StatusText
        {
            get
            {
                lock (_gate)
                {
                    // net/disk counts are the whole point of the tile-aligned key: if panning
                    // around a town keeps incrementing `net`, the overscan is not doing its job.
                    return "poiagg=" + _placements.Count + "markers z" + _coveredZoom
                         + " net=" + _netFetches + " disk=" + _diskHits
                         + (_fetching ? " fetching" : "")
                         + (LastError == null ? "" : "  ERR[" + LastError + "]");
                }
            }
        }

        /// <summary>
        /// POIs inside the given global-pixel rectangle. Never blocks: returns whatever the last
        /// completed lookup holds and starts a new one in the background when the view has moved
        /// outside the covered area, raising <see cref="PoisChanged"/> when it lands.
        /// </summary>
        public List<PoiPlacement> GetVisible(int zoom, double centerLon, double centerLat,
                                             double viewportWidth, double viewportHeight,
                                             double minGlobalX, double minGlobalY,
                                             double maxGlobalX, double maxGlobalY)
        {
            EnsureCoverage(zoom, centerLon, centerLat, viewportWidth, viewportHeight);

            var result = new List<PoiPlacement>();
            lock (_gate)
            {
                if (_coveredZoom != zoom) return result; // stale zoom - positions would be wrong
                foreach (var p in _placements)
                {
                    if (p.GlobalX < minGlobalX || p.GlobalX > maxGlobalX) continue;
                    if (p.GlobalY < minGlobalY || p.GlobalY > maxGlobalY) continue;
                    result.Add(p);
                }
            }
            return result;
        }

        private void EnsureCoverage(int zoom, double centerLon, double centerLat,
                                    double viewportWidth, double viewportHeight)
        {
            long tx0, ty0, tx1, ty1;
            BoundingBox want = TileAlignedBox(zoom, centerLon, centerLat, viewportWidth, viewportHeight,
                                              out tx0, out ty0, out tx1, out ty1);
            BoundingBox view = BoundingBox.FromCenter(centerLon, centerLat, zoom, viewportWidth, viewportHeight);

            lock (_gate)
            {
                if (_fetching) return;
                // Re-query only when the VIEWPORT leaves what was fetched - not when the wanted
                // box differs - otherwise every one-pixel pan would trigger a round trip.
                if (_coveredZoom == zoom && Contains(_coveredBox, view)) return;
                _fetching = true;
            }

            Task.Run(() =>
            {
                try { Fetch(zoom, want, tx0, ty0, tx1, ty1); }
                catch (Exception ex)
                {
                    // Task.Run bodies must never throw - an escaping exception here is discarded
                    // unobserved and would leave _fetching stuck true, permanently freezing the
                    // POI layer with no message anywhere.
                    LastError = ex.GetType().Name + " " + ex.Message;
                    System.Diagnostics.Debug.WriteLine("poiagg: " + LastError);
                }
                finally { lock (_gate) _fetching = false; }
            });
        }

        private static bool Contains(BoundingBox outer, BoundingBox inner)
        {
            return inner.MinLon >= outer.MinLon && inner.MaxLon <= outer.MaxLon
                && inner.MinLat >= outer.MinLat && inner.MaxLat <= outer.MaxLat;
        }

        /// <summary>
        /// The viewport's tile range grown by <see cref="OverscanTiles"/> on every side, as a
        /// lat/lon box plus the tile indices it came from. Working in global pixels and snapping
        /// to tile boundaries is what makes the result depend only on WHICH TILES are in view -
        /// the property that lets the cache key be reused.
        /// </summary>
        private static BoundingBox TileAlignedBox(int zoom, double centerLon, double centerLat,
                                                  double viewportWidth, double viewportHeight,
                                                  out long tx0, out long ty0, out long tx1, out long ty1)
        {
            double cx, cy;
            PoiAggProtocol.ToGlobalPixels(centerLon, centerLat, zoom, TileSizePixels, out cx, out cy);

            double minX = cx - viewportWidth / 2.0, maxX = cx + viewportWidth / 2.0;
            double minY = cy - viewportHeight / 2.0, maxY = cy + viewportHeight / 2.0;

            tx0 = (long)Math.Floor(minX / TileSizePixels) - OverscanTiles;
            ty0 = (long)Math.Floor(minY / TileSizePixels) - OverscanTiles;
            tx1 = (long)Math.Floor(maxX / TileSizePixels) + OverscanTiles;
            ty1 = (long)Math.Floor(maxY / TileSizePixels) + OverscanTiles;

            // Clamp in Y only. Latitude runs out at the poles, longitude wraps - and a box that
            // wrapped would come back inverted, so it is left alone; this corpus is nowhere near
            // the antimeridian and the rest of the viewer shares that limitation.
            long tiles = 1L << zoom;
            if (ty0 < 0) ty0 = 0;
            if (ty1 > tiles - 1) ty1 = tiles - 1;

            double lonMin, latMax, lonMax, latMin;
            PoiAggProtocol.FromGlobalPixels(tx0 * (double)TileSizePixels, ty0 * (double)TileSizePixels,
                                            zoom, TileSizePixels, out lonMin, out latMax);
            PoiAggProtocol.FromGlobalPixels((tx1 + 1) * (double)TileSizePixels, (ty1 + 1) * (double)TileSizePixels,
                                            zoom, TileSizePixels, out lonMax, out latMin);
            return new BoundingBox(lonMin, latMin, lonMax, latMax);
        }

        private void Fetch(int zoom, BoundingBox box, long tx0, long ty0, long tx1, long ty1)
        {
            byte[] response = null;
            string path = CachePath(zoom, tx0, ty0, tx1, ty1);
            try
            {
                if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < CacheMaxAge)
                    response = File.ReadAllBytes(path);
            }
            catch (Exception ex) { LastError = "cache read: " + ex.Message; response = null; }

            PoiLookupResult parsed = null;
            if (response != null)
            {
                try { parsed = PoiAggProtocol.ParseLookupResponse(response); }
                catch (Exception) { parsed = null; } // unusable cache entry - refetch below
            }

            if (parsed == null)
            {
                response = Post(PoiAggProtocol.BuildLookupBox(box, zoom, new PoiLookupOptions()));
                parsed = PoiAggProtocol.ParseLookupResponse(response);
                WriteCache(path, response);
                lock (_gate) _netFetches++;
            }
            else lock (_gate) _diskHits++;

            var placements = new List<PoiPlacement>(parsed.Markers.Count);
            foreach (var m in parsed.Markers)
            {
                if (m.Lat == 0 && m.Lon == 0) continue; // no mark sub-struct - nothing to place
                double gx, gy;
                PoiAggProtocol.ToGlobalPixels(m.Lon, m.Lat, zoom, MainWindow.TileSize, out gx, out gy);
                placements.Add(new PoiPlacement
                {
                    GlobalX = gx,
                    GlobalY = gy,
                    Lat = m.Lat,
                    Lon = m.Lon,
                    TypeId = m.TypeId,
                    Id = m.Id,
                    Title = m.Title,
                });
            }

            lock (_gate)
            {
                _placements = placements;
                _coveredBox = box;
                _coveredZoom = zoom;
                LastError = null;
            }
            var handler = PoisChanged;
            if (handler != null) handler();
        }

        private byte[] Post(byte[] request)
        {
            using (var message = new HttpRequestMessage(HttpMethod.Post, PoiAggProtocol.DefaultEndpoint))
            using (var content = new ByteArrayContent(request))
            {
                content.Headers.ContentType = new MediaTypeHeaderValue(PoiAggProtocol.ContentType);
                message.Content = content;
                // Required: without it the endpoint answers with an XML error page, not FRPC.
                message.Headers.Accept.ParseAdd(PoiAggProtocol.ContentType);
                using (var response = _http.SendAsync(message).GetAwaiter().GetResult())
                {
                    response.EnsureSuccessStatusCode();
                    return response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                }
            }
        }

        /// <summary>Cache key is the zoom plus the TILE RANGE - integers, so it is exact. Keying
        /// on rounded lat/lon instead (as an earlier version did) made every fetch produce a
        /// unique file, since the box followed the live view centre.</summary>
        private string CachePath(int zoom, long tx0, long ty0, long tx1, long ty1)
        {
            string key = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "z{0}_{1}_{2}_{3}_{4}.frpc", zoom, tx0, ty0, tx1, ty1);
            return Path.Combine(_cacheDir, key);
        }

        private void WriteCache(string path, byte[] bytes)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch (Exception ex) { LastError = "cache write: " + ex.Message; }
        }
    }
}
