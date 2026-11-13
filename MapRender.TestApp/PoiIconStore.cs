using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using MapRender.Platform;
using MapRender.Poi;
using MapRender.Raster;

namespace MapRender.TestApp
{
    /// <summary>
    /// Phase 7 step 2+3: resolves a POI typeId to a decoded icon sprite, backed by a disk cache
    /// under %TEMP%.
    ///
    /// Two things are fetched from the network and both are cached:
    ///   1. the catalog - one FRPC "poiicons" call giving typeId -&gt; icon_id -&gt; {id,w,h}
    ///      (PoiIconCatalog in MapRender.Shared). Stored as the RAW response so a cached catalog
    ///      replays through exactly the same parser as a live one; re-fetched once it is older
    ///      than CatalogMaxAge.
    ///   2. the icon PNGs - one per icon_id, shared by many typeIds. Stored under icons\.
    ///
    /// Lookup is synchronous and non-blocking because it is called from the render/label pass: a
    /// miss returns false and queues a background fetch, then raises <see cref="IconsChanged"/>
    /// once something new landed so the view can redraw. Nothing here ever blocks the UI thread
    /// on the network.
    ///
    /// A failed fetch is remembered as a permanent miss for the session (not retried on every
    /// frame), because the common cause is a typeId with no icon at all, which is normal - the
    /// catalog genuinely has no poitype row for some types.
    /// </summary>
    public sealed class PoiIconStore
    {
        /// <summary>Matches the scale mapy.cz's own client requests (?scale=2), i.e. HiDPI art.</summary>
        public const double IconScale = 2.0;

        private static readonly TimeSpan CatalogMaxAge = TimeSpan.FromDays(7);

        private readonly IImageDecoder _decoder;
        private readonly string _cacheDir;
        private readonly string _iconDir;
        private readonly string _catalogPath;
        private readonly HttpClient _http;

        private readonly object _gate = new object();
        private readonly Dictionary<long, SpriteImage> _sprites = new Dictionary<long, SpriteImage>();
        private readonly HashSet<long> _inFlight = new HashSet<long>();
        private readonly HashSet<long> _failed = new HashSet<long>();

        private PoiIconCatalog _catalog;
        private bool _catalogRequested;

        /// <summary>Raised (on a background thread) after a catalog or icon fetch that added
        /// something new. The viewer should marshal to the UI thread and refresh.</summary>
        public event Action IconsChanged;

        public PoiIconStore(IImageDecoder decoder, string cacheDir = null)
        {
            if (decoder == null) throw new ArgumentNullException(nameof(decoder));
            _decoder = decoder;
            _cacheDir = cacheDir ?? Path.Combine(Path.GetTempPath(), "HikeMapy", "poi");
            _iconDir = Path.Combine(_cacheDir, "icons");
            _catalogPath = Path.Combine(_cacheDir, "poiicons.frpc");

            _http = new HttpClient();
            // Same browser-shaped headers PoiAggClient uses - this is mapy.com's own frontend
            // channel, not a keyed product API, and an obviously non-browser client gets refused.
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:128.0) Gecko/20100101 Firefox/128.0");
            _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("cs,sk;q=0.8,en;q=0.6");
            _http.DefaultRequestHeaders.Referrer = new Uri("https://mapy.com/");
            _http.DefaultRequestHeaders.Add("Origin", "https://mapy.com");
        }

        public string CacheDirectory { get { return _cacheDir; } }

        /// <summary>True once the catalog is loaded; until then every lookup misses.</summary>
        public bool CatalogReady { get { lock (_gate) return _catalog != null; } }

        /// <summary>Diagnostics for the viewer's status line.</summary>
        public string StatusText
        {
            get
            {
                lock (_gate)
                {
                    string err = LastError == null ? "" : "  ERR[" + LastError + "]";
                    if (_catalog == null)
                        return (_catalogRequested ? "catalog=loading" : "catalog=idle") + err;
                    return "catalog=" + _catalog.TypeCount + "types/" + _catalog.IconCount + "icons"
                         + " sprites=" + _sprites.Count + " inflight=" + _inFlight.Count
                         + " failed=" + _failed.Count + err;
                }
            }
        }

        /// <summary>
        /// Icon sprite for a POI typeId (attribute 2014561120). Returns false without blocking
        /// when the icon isn't in memory yet - the fetch is queued and IconsChanged fires later.
        /// </summary>
        public bool TryGetIcon(long typeId, out SpriteImage sprite)
        {
            sprite = null;
            PoiIconCatalog catalog;
            lock (_gate)
            {
                if (_catalog == null)
                {
                    EnsureCatalogRequestedLocked();
                    return false;
                }
                catalog = _catalog;
            }

            PoiIconInfo info;
            if (!catalog.TryGetIcon(typeId, out info)) return false;

            lock (_gate)
            {
                if (_sprites.TryGetValue(info.Id, out sprite)) return sprite != null;
                if (_failed.Contains(info.Id) || !_inFlight.Add(info.Id)) return false;
            }

            long iconId = info.Id;
            Task.Run(() => RunGuarded("icon " + iconId, () => LoadIcon(iconId),
                () => { lock (_gate) _inFlight.Remove(iconId); }));
            return false;
        }

        /// <summary>Kicks off the catalog load if it hasn't started. Safe to call repeatedly.</summary>
        public void EnsureCatalog()
        {
            lock (_gate) EnsureCatalogRequestedLocked();
        }

        private void EnsureCatalogRequestedLocked()
        {
            if (_catalogRequested) return;
            _catalogRequested = true;
            Task.Run(() => RunGuarded("catalog load", LoadCatalog,
                () => { lock (_gate) _catalogRequested = false; }));
        }

        /// <summary>
        /// Task.Run bodies must not be allowed to throw. An escaping exception here becomes an
        /// unobserved task exception - silently discarded - leaving _catalogRequested true and
        /// _catalog null forever, so EnsureCatalog would never retry and the POI layer would be
        /// permanently dead with no message anywhere. The inner methods catch the failures they
        /// expect; this is the backstop for the ones they don't (an unexpected file-system error
        /// reading the cache is the obvious candidate, since only IOException is handled there).
        /// </summary>
        private void RunGuarded(string what, Action body, Action onFailure)
        {
            try { body(); }
            catch (Exception ex)
            {
                LastError = what + ": " + ex.GetType().Name + " " + ex.Message;
                System.Diagnostics.Debug.WriteLine("poi " + LastError);
                if (onFailure != null) onFailure();
            }
        }

        /// <summary>Last failure seen by any background load, for the viewer's status line -
        /// otherwise these failures are invisible outside a debugger.</summary>
        public string LastError { get; private set; }

        private void LoadCatalog()
        {
            byte[] raw = null;
            try
            {
                if (File.Exists(_catalogPath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(_catalogPath) < CatalogMaxAge)
                    raw = File.ReadAllBytes(_catalogPath);
            }
            catch (Exception ex)
            {
                // Any failure reading the cache, not just IOException: an unreadable cache entry
                // must degrade to "fetch it again", never to a dead layer.
                LastError = "catalog cache read: " + ex.Message;
                raw = null;
            }

            bool fromDisk = raw != null;
            PoiIconCatalog parsed = null;
            if (fromDisk)
            {
                // A cache entry that no longer parses (truncated write, or an error page saved by
                // an older build) must not poison the session - drop it and refetch.
                try { parsed = PoiIconCatalog.Parse(raw); }
                catch (Exception) { parsed = null; raw = null; }
            }

            if (parsed == null)
            {
                try
                {
                    raw = PostFrpc(PoiIconCatalog.BuildRequest());
                    parsed = PoiIconCatalog.Parse(raw);
                    WriteCacheFile(_catalogPath, raw);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("poiicons fetch failed: " + ex.Message);
                    lock (_gate) _catalogRequested = false; // allow a later retry
                    return;
                }
            }

            lock (_gate) _catalog = parsed;
            RaiseChanged();
        }

        private void LoadIcon(long iconId)
        {
            string path = Path.Combine(_iconDir, iconId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                                                 + "@" + IconScale.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".png");
            byte[] png = null;
            try { if (File.Exists(path)) png = File.ReadAllBytes(path); }
            catch (Exception ex) { LastError = "icon cache read " + iconId + ": " + ex.Message; png = null; }

            SpriteImage sprite = null;
            if (png != null)
            {
                try { sprite = _decoder.Decode(png); }
                catch (Exception ex) { LastError = "icon cache decode " + iconId + ": " + ex.Message; sprite = null; }
            }

            if (sprite == null)
            {
                try
                {
                    png = _http.GetByteArrayAsync(PoiIconCatalog.IconUrl(iconId, IconScale)).GetAwaiter().GetResult();
                    sprite = _decoder.Decode(png);
                    WriteCacheFile(path, png);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("poi icon " + iconId + " fetch failed: " + ex.Message);
                    lock (_gate) { _inFlight.Remove(iconId); _failed.Add(iconId); }
                    return;
                }
            }

            lock (_gate) { _inFlight.Remove(iconId); _sprites[iconId] = sprite; }
            RaiseChanged();
        }

        private byte[] PostFrpc(byte[] request)
        {
            using (var message = new HttpRequestMessage(HttpMethod.Post, "https://mapy.com/api/poiagg"))
            using (var content = new ByteArrayContent(request))
            {
                content.Headers.ContentType = new MediaTypeHeaderValue("application/x-frpc");
                message.Content = content;
                // Per-request, not a default header: /poiagg returns an XML error page instead of
                // FRPC without it (first bytes "<?"), but sending it on the icon image GETs would
                // be wrong.
                message.Headers.Accept.ParseAdd("application/x-frpc");
                using (var response = _http.SendAsync(message).GetAwaiter().GetResult())
                {
                    response.EnsureSuccessStatusCode();
                    return response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                }
            }
        }

        /// <summary>Write-then-rename, so a killed process can never leave a half-written cache
        /// entry that a later run would happily parse as truncated data.</summary>
        private static void WriteCacheFile(string path, byte[] bytes)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch (IOException ex)
            {
                System.Diagnostics.Debug.WriteLine("poi cache write failed: " + ex.Message);
            }
        }

        private void RaiseChanged()
        {
            var handler = IconsChanged;
            if (handler != null) handler();
        }
    }
}
