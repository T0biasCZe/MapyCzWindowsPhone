using System;
using System.Collections.Generic;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage;
using Windows.Storage.Streams;
using MapRender.Platform;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Modules.Renderer;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>
    /// ITileStore backed by a live vectmap.mapy.cz fetch for the three data kinds that actually
    /// render anything on the phone today (main ".br4" vector tiles, base raster layers,
    /// "terrain-v1" elevation PNGs), each tiered: in-memory cache, then SourceTileDiskCache
    /// (fresh), then a live HTTP GET (cached to disk on success), then SourceTileDiskCache again
    /// (stale - a network-failed fallback, offline resilience) - then null, tile unavailable. See
    /// GetBr4Bytes/GetRasterLayerBytes/GetElevationTileBytes's own doc comments.
    ///
    /// NO bundled fallback tier for any of the three (removed 2026-09-11, explicit request) - the
    /// small hand-picked bundled Assets/MapData/tiles|terrain-v1 slice this app shipped with
    /// early on covers one tiny original test area, so for literally any other real-world
    /// location the fallback was a guaranteed miss: StorageFile.GetFileFromApplicationUriAsync
    /// throws on ANY missing bundled asset (with no way to check existence first the way the disk
    /// caches' own in-memory index lets them avoid that cost), so this reliably threw once per
    /// tile, on every tile outside that one area, forever - real symptom this session: a burst of
    /// first-chance AggregateExceptions plus wasted time on that throw+catch, found via VS's own
    /// "break on throw" exception setting pointing straight at ReadFile's
    /// GetFileFromApplicationUriAsync call.
    ///
    /// GetStyleBytes/GetSpriteBytes stay bundled-only by design (small design assets that ship
    /// with the app, not per-location tile/terrain data - no live/disk tier for either). style.xml
    /// is fixed, always-present content, so GetStyleBytes calls ReadFile unconditionally same as
    /// before. GetSpriteBytes got its OWN fix instead (2026-09-11, see BundledSpriteNames' own
    /// doc comment): real .br4 tile data references far more symbol keys than the small bundle
    /// ever shipped, so it now checks a one-time folder enumeration before ever calling ReadFile,
    /// rather than reliably throwing on every missing symbol.
    ///
    /// Reads bundled bytes via StorageFile.GetFileFromApplicationUriAsync (ms-appx:///...), NOT
    /// System.IO.File - confirmed the hard way while building this: the wpa81 sandboxed
    /// reference-assembly profile does not expose System.IO.File/Directory at all (same class
    /// of gap as the missing System.Console/RegexOptions.Compiled found during the S6/S7
    /// spike, see PHONE-SPIKE-RESULTS.md). ITileStore's contract is synchronous, so every
    /// lookup (bundled read, disk cache, network fetch alike) blocks on .AsTask().Result - safe
    /// only because RendererModule only ever calls this store from inside IBackgroundRunner.Run,
    /// never on the UI thread (same reasoning as RTImageDecoder.Decode/MapyHttpClient).
    ///
    /// Fixed relative layout for GetStyleBytes/GetSpriteBytes' still-bundled reads (not
    /// FileTileStore's recursive filename search - the bundle is small and hand-curated, so the
    /// exact path for each lookup kind is known up front): symbols/symbols/{key}.png.
    /// </summary>
    public sealed class RTTileStore : ITileStore
    {
        private const string Root = "ms-appx:///Assets/MapData/";
        private readonly Dictionary<string, byte[]> _cache = new Dictionary<string, byte[]>();
        private const int MaxMemoryEntries = 600;
        private readonly Queue<string> _cacheOrder = new Queue<string>();       // keys in the order they entered _cache (oldest first)

        /// <summary>The map style this store serves. Fixed at construction: a streamer that outlives a style switch keeps
        /// rendering (and caching under the suffix of) the style it started with.</summary>
        public readonly MapStyleInfo Style;

        public RTTileStore() : this(MapStyleSettings.Current) { }

        public RTTileStore(MapStyleInfo style)
        {
            Style = style ?? MapStyleSettings.Tourist;
        }

        // mapy.com's own live web client requests this revision today (captured via its real
        // browser traffic) - confirmed structurally IDENTICAL to the "17" revision the bundled
        // style.xml/symbol catalog were built against (Br4Decoder.exe debug on a same-coordinate
        // tile from each: same outer container kind, same innerVersion, same itemTypeCount/typeId
        // set - only the feature content itself was refreshed, not the wire schema). If mapy.cz
        // eventually retires this revision, re-run that same structural diff before bumping it
        // again - don't just swap the number.
        // (Per style now: MapStyleInfo.TileRevision - the winter style was written for revision 30, whose type ids differ.)

        // Matches hillshadeAndSlopeLayer's own <source type="online" path="..."> in style.xml -
        // duplicated here rather than threaded through from the parsed MapStyle, same as
        // the tile revision: RTTileStore already duplicates its bundled-asset layout
        // independently of the style file, and this store is constructed before the style is
        // even loaded (RendererModule reads GetStyleBytes() first).
        private const string TerrainUrlBase = "https://vectmap.mapy.cz/wasm/tiles/terrain-v1/";

        // Base raster layers: {ver}/{setId}/map/{path}/{z}-{x}-{y}, no file extension.
        // BR4-FORMAT-SPEC.md flags {setId} as "not stable, a real client must discover it at
        // runtime" (one capture session used 108 at low zoom and 72 at high). That turns out NOT
        // to matter: the server ignores the segment entirely - 108, 72, 1, 999 and even "abc" all
        // return byte-identical content, as do style versions 17 and 19. Verified further by
        // fetching background-base/5-17-10 live and diffing it against the one bundled copy of
        // that same tile: identical bytes. So this stays a fixed string, and the doc's
        // discovery-mechanism warning can be disregarded for this URL family.
        private const string RasterUrlBase = "https://vectmap.mapy.cz/wasm/styles/19/108/map/";

        // Both endpoints send "Cache-Control: max-age=604800" (7 days, confirmed via curl) -
        // reused directly as this store's own disk-cache freshness window rather than inventing
        // a separate number.
        private static readonly long SourceTileMaxAgeTicks = TimeSpan.FromDays(7).Ticks;

        // RendererModule renders multiple tiles concurrently (one Task.Run per in-flight
        // tile), and every one of them reads/writes THIS store's _cache - a plain Dictionary
        // is not thread-safe under concurrent access from multiple threads at once, unlike
        // RendererModule's own dictionaries (which are UI-thread-only by discipline, see that
        // class's doc comment). This lock is the fix for the other half of the "tiles
        // sometimes don't show, fixes itself on a nudge" bug: a corrupted Dictionary can throw
        // or silently misbehave on a concurrent read/write, which TileRenderer.Render would
        // see as "no bytes for this tile" - background-only, no error, no retry until
        // something else re-requests the same key.
        private readonly object _lock = new object();

        public byte[] GetStyleBytes()
        {
            byte[] bytes = ReadCached("style:" + Style.Id, () => ReadFile(Root + Style.FileName));
            StartSpritePrefetch(bytes);
            return bytes;
        }

        // ---- style sprites: bundled, else downloaded once and kept on disk ----

        private const string SymbolUrlBase = "https://vectmap.mapy.cz/wasm/styles/19/108/map/symbols/";
        private static readonly Regex SymbolKeyPattern = new Regex("resf:///symbols\\?key=([A-Za-z0-9_\\-]+)");
        private static readonly object _spriteLock = new object();
        private static readonly Dictionary<string, long> _spriteFailedUntil = new Dictionary<string, long>();
        private static readonly HashSet<string> _prefetched = new HashSet<string>();
        private const long SpriteRetryTicks = 10L * 60L * TimeSpan.TicksPerSecond;      // a failed sprite is retried after 10 minutes

        /// <summary>Once per style (per app run): downloads every sprite the style names that is neither bundled nor
        /// cached, in the background, so tile renders never wait on one.</summary>
        private void StartSpritePrefetch(byte[] styleBytes)
        {
            if (styleBytes == null) return;
            lock (_spriteLock) if (!_prefetched.Add(Style.Id)) return;
            Task.Factory.StartNew(() =>
            {
                try
                {
                    var keys = new HashSet<string>();
                    foreach (Match m in SymbolKeyPattern.Matches(System.Text.Encoding.UTF8.GetString(styleBytes, 0, styleBytes.Length)))
                        keys.Add(m.Groups[1].Value);
                    int fetched = 0, failed = 0;
                    foreach (string key in keys)
                    {
                        if (BundledSpriteNames.Contains(key) || SourceTileDiskCache.TryLoadStale("sym_" + key, 0, 0, 0) != null) continue;
                        if (GetSpriteBytes(key) != null) fetched++; else failed++;
                    }
                    Terrain3D.Terrain3DLog.Write("sprites for style " + Style.Id + ": " + keys.Count + " in the style, " + fetched + " downloaded, " + failed + " FAILED (those symbols are missing on the map)");
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[RTTileStore] sprite prefetch failed: " + ex.GetType().Name); }
            }, TaskCreationOptions.LongRunning);
        }

        /// <summary>Tiered lookup: in-memory cache -&gt; SourceTileDiskCache (fresh) -&gt; live
        /// HTTP GET (cached to disk on success) -&gt; SourceTileDiskCache (stale, network-failed
        /// fallback) -&gt; null (no bundled fallback - see this class's own doc comment). Same
        /// graceful-miss contract as every tier already had on its own - TileRenderer treats a
        /// null exactly like "no features from that tile" regardless of which tier produced it,
        /// or none did.</summary>
        public byte[] GetBr4Bytes(int zoom, long x, long y)
        {
            string fileName = zoom + "-" + x + "-" + y + ".br4";
            return ReadCached(fileName, () =>
            {
                // Another tile revision is another set of files: its own cache kind, so styles never see each other's tiles. Revision 19 keeps the
                // original kind, so the existing cache stays valid.
                string kind = Style.TileRevision == "19" ? "vec" : "vec" + Style.TileRevision;
                byte[] fresh = SourceTileDiskCache.TryLoad(kind, zoom, x, y, SourceTileMaxAgeTicks);
                if (fresh != null) return fresh;

                string url = "https://vectmap.mapy.cz/wasm/tiles/" + Style.TileRevision + "/" + fileName;
                byte[] live = MapyHttpClient.GetBytes(url);
                if (live != null)
                {
                    SourceTileDiskCache.Save(kind, zoom, x, y, live);
                    return live;
                }

                return SourceTileDiskCache.TryLoadStale(kind, zoom, x, y);
            });
        }

        private static readonly object _bundledSpritesLock = new object();
        private static HashSet<string> _bundledSpriteNames; // filename without ".png" - null until first use

        /// <summary>Enumerates ms-appx:///Assets/MapData/symbols/symbols/ ONCE per app session -
        /// lets GetSpriteBytes skip a doomed GetFileFromApplicationUriAsync call entirely for a
        /// symbol key that was never bundled, instead of throwing (and catching) every single
        /// time real .br4 tile data references it. Confirmed 2026-09-11: the burst of
        /// AggregateExceptions traced to ReadFile was THIS - GetBr4Bytes/GetRasterLayerBytes/
        /// GetElevationTileBytes's own bundled fallback was already removed by then, so what was
        /// left throwing was individual missing symbol PNGs (obora/tramvaj/sklenik2/... - real
        /// map icon glyphs the small original bundle only ever covered a subset of). Same "check
        /// an index before touching the filesystem" lesson as DiskTileCache/SourceTileDiskCache/
        /// PoiIconCache's own in-memory indexes - the bundle is fixed content (never changes after
        /// install), so a one-time enumeration is authoritative for the app's whole lifetime.</summary>
        private static HashSet<string> BundledSpriteNames
        {
            get
            {
                lock (_bundledSpritesLock)
                {
                    if (_bundledSpriteNames != null) return _bundledSpriteNames;
                    _bundledSpriteNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        // No StorageFolder.GetFolderFromApplicationUriAsync on this profile
                        // (only StorageFile has the ms-appx:// Uri overload, used by ReadFile
                        // above) - navigate from the package's own install folder instead.
                        StorageFolder folder = Windows.ApplicationModel.Package.Current.InstalledLocation
                            .GetFolderAsync("Assets\\MapData\\symbols\\symbols").AsTask().Result;
                        foreach (StorageFile f in folder.GetFilesAsync().AsTask().Result)
                        {
                            if (f.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                                _bundledSpriteNames.Add(f.Name.Substring(0, f.Name.Length - ".png".Length));
                        }
                    }
                    catch
                    {
                        // Enumeration itself failed (shouldn't happen for package content, but
                        // never worth crashing over) - every sprite lookup then falls through to
                        // "not bundled" below and misses cleanly, same graceful-miss contract as
                        // everywhere else, just without this set's fast-path skip.
                    }
                    return _bundledSpriteNames;
                }
            }
        }

        /// <summary>bundled -> memory -> disk (sprite keys carry a content hash, so a saved one never goes stale) ->
        /// download. NOT through ReadCached: that keeps a null forever, and one failed download must not hide a sprite for
        /// the rest of the session - a failure is only remembered for ten minutes.</summary>
        public byte[] GetSpriteBytes(string key)
        {
            if (string.IsNullOrEmpty(key) || !Regex.IsMatch(key, "^[A-Za-z0-9_\\-]+$")) return null;
            string memKey = "sprite:" + key;
            lock (_lock)
            {
                byte[] hit;
                if (_cache.TryGetValue(memKey, out hit) && hit != null) return hit;
            }

            byte[] bytes = null;
            if (BundledSpriteNames.Contains(key)) bytes = ReadFile(Root + "symbols/symbols/" + key + ".png");
            if (bytes == null) bytes = SourceTileDiskCache.TryLoadStale("sym_" + key, 0, 0, 0);
            if (bytes == null)
            {
                lock (_spriteLock)
                {
                    long until;
                    if (_spriteFailedUntil.TryGetValue(key, out until) && DateTime.UtcNow.Ticks < until) return null;
                }
                bytes = MapyHttpClient.GetBytes(SymbolUrlBase + key);
                // A sprite is a PNG; anything else is an error body.
                if (bytes != null && (bytes.Length < 8 || bytes[0] != 0x89 || bytes[1] != 0x50)) bytes = null;
                if (bytes != null) SourceTileDiskCache.Save("sym_" + key, 0, 0, 0, bytes);
                else lock (_spriteLock) _spriteFailedUntil[key] = DateTime.UtcNow.Ticks + SpriteRetryTicks;
            }

            if (bytes != null) lock (_lock) _cache[memKey] = bytes;
            return bytes;
        }

        /// <summary>Tiered lookup, same tier order as GetBr4Bytes/GetElevationTileBytes (no
        /// bundled fallback - see this class's own doc comment). These are the always-on base
        /// raster layers (background-common-2x below zoom 7, background-base from 7 up - see
        /// style.xml's &lt;rasterLayer&gt; declarations), and they matter far more than their
        /// "background" name suggests: at low zoom they ARE most of what the map looks like.</summary>
        public byte[] GetRasterLayerBytes(string path, int zoom, long x, long y)
        {
            string fileName = zoom + "-" + x + "-" + y + ".png";
            string cacheKey = "rl:" + path + ":" + fileName;
            return ReadCached(cacheKey, () =>
            {
                byte[] fresh = SourceTileDiskCache.TryLoad("rl:" + path, zoom, x, y, SourceTileMaxAgeTicks);
                if (fresh != null) return fresh;

                string url = RasterUrlBase + path + "/" + zoom + "-" + x + "-" + y;
                byte[] live = MapyHttpClient.GetBytes(url);
                if (live != null)
                {
                    SourceTileDiskCache.Save("rl:" + path, zoom, x, y, live);
                    return live;
                }

                return SourceTileDiskCache.TryLoadStale("rl:" + path, zoom, x, y);
            });
        }

        /// <summary>Tiered lookup, same shape and tier order as GetBr4Bytes above (in-memory -&gt;
        /// SourceTileDiskCache fresh -&gt; live HTTP GET -&gt; SourceTileDiskCache stale -&gt; null,
        /// no bundled fallback - see this class's own doc comment). hillshadeAndSlopeLayer's real
        /// &lt;source&gt; Path in style.xml is exactly this live mapserver URL (type="online") -
        /// see TerrainUrlBase's own doc comment for why it's duplicated here rather than read
        /// from the parsed style.</summary>
        public byte[] GetElevationTileBytes(int tileZoom, long x, long y)
        {
            string cacheKey = "elev:" + tileZoom + "-" + x + "-" + y + ".png";
            return ReadCached(cacheKey, () =>
            {
                byte[] fresh = SourceTileDiskCache.TryLoad("elev", tileZoom, x, y, SourceTileMaxAgeTicks);
                if (fresh != null) return fresh;

                // No ".png" extension on the wire (confirmed via curl) even though the cache
                // keeps one locally for clarity/tooling - RTImageDecoder sniffs the format from
                // content, not the name, so this is purely cosmetic here.
                string url = TerrainUrlBase + tileZoom + "-" + x + "-" + y;
                byte[] live = MapyHttpClient.GetBytes(url);
                if (live != null)
                {
                    SourceTileDiskCache.Save("elev", tileZoom, x, y, live);
                    return live;
                }

                return SourceTileDiskCache.TryLoadStale("elev", tileZoom, x, y);
            });
        }

        private byte[] ReadCached(string cacheKey, Func<byte[]> produce)
        {
            lock (_lock)
            {
                byte[] cached;
                if (_cache.TryGetValue(cacheKey, out cached)) return cached;
            }

            // The actual read/fetch happens OUTSIDE the lock - it's the slow part (async I/O or
            // network, blocked on synchronously) and holding the lock across it would serialize
            // every concurrent tile render onto one lookup at a time, defeating the point of
            // rendering tiles in parallel. A duplicate fetch on a cache-miss race is harmless
            // (same bytes either way) and rare.
            byte[] result = produce();

            // A miss (null) is not remembered: the store now lives as long as the app (see MapTileStreamer's shared backend), and one failed
            // download must not hide a tile until the app is restarted.
            if (result != null)
            {
                lock (_lock)
                {
                    // The memory copies are only a shortcut over the disk cache. When they pile up (the store now lives as long as the app), the OLDEST
                    // half goes (in the order they were added), not everything - dropping all of them would make the next burst of renders re-read
                    // every tile from disk at once. The style is never dropped.
                    if (_cache.Count >= MaxMemoryEntries)
                    {
                        while (_cache.Count > MaxMemoryEntries / 2 && _cacheOrder.Count > 0)
                        {
                            string oldest = _cacheOrder.Dequeue();
                            if (!oldest.StartsWith("style:", StringComparison.Ordinal)) _cache.Remove(oldest);
                        }
                    }
                    if (!_cache.ContainsKey(cacheKey)) _cacheOrder.Enqueue(cacheKey);
                    _cache[cacheKey] = result;
                }
            }
            return result;
        }

        private static byte[] ReadFile(string uri)
        {
            try
            {
                StorageFile file = StorageFile.GetFileFromApplicationUriAsync(new Uri(uri)).AsTask().Result;
                IBuffer buffer = FileIO.ReadBufferAsync(file).AsTask().Result;
                return buffer.ToArray();
            }
            catch (Exception ex)
            {
                // Only GetStyleBytes/GetSpriteBytes call this now (2026-09-11: the tiered
                // tile/raster/terrain lookups no longer fall back here at all - see this class's
                // own doc comment for why). A miss here means a genuinely missing bundled design
                // asset (style.xml or a symbol PNG), not "this location isn't in the offline
                // slice" - worth still logging (found via VS's own "break on throw" exception
                // setting that this exact line was throwing a burst of first-chance
                // AggregateExceptions before the tiered methods stopped calling it), same
                // not-a-hard-failure contract every ITileStore implementation upholds -
                // TileRenderer/the style/symbol loaders all treat null as "nothing from here".
                System.Diagnostics.Debug.WriteLine("[RTTileStore] bundled read failed for " + uri + " - " + ex.GetType().Name);
                return null;
            }
        }
    }
}
