using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Windows.Storage;

namespace MapyCzWpClientRT.Modules.Renderer
{
    /// <summary>
    /// Persists RAW SOURCE BYTES fetched live from vectmap.mapy.cz (main ".br4" vector tiles and
    /// "terrain-v1" elevation PNGs - see RTTileStore's tiered GetBr4Bytes/GetElevationTileBytes)
    /// to Windows.Storage.ApplicationData.LocalFolder\SourceTileCache, so a tile only needs to be
    /// downloaded once per its whole TTL window instead of on every app launch/pan-back.
    ///
    /// A DIFFERENT cache from DiskTileCache, not a variant of it: DiskTileCache stores DECODED,
    /// SCALE-BAKED PIXELS (cheap to regenerate from source data, expensive to recompute from
    /// scratch); this stores the SOURCE BYTES a network round trip actually buys (cheap to turn
    /// into pixels locally, expensive to re-download). Same on-disk index-file pattern as that
    /// class (see its own doc comment for the fuller "why a plain LRU index, why file-name-based
    /// keys" reasoning) adapted for this cache's own two differences from it:
    ///
    ///   1. A TTL, not just an eviction cap - source data can genuinely go stale (mapy.cz updates
    ///      its map data over time), so TryLoad refuses an entry older than the caller's maxAge
    ///      even if it's still on disk. TryLoadStale is the deliberate escape hatch for "the live
    ///      fetch just failed, an old tile beats a blank one" - RTTileStore's own tiered lookup
    ///      falls back to it, never straight to a blank tile, when offline.
    ///   2. The index's one timestamp column serves BOTH purposes at once (TTL clock AND
    ///      eviction order) rather than DiskTileCache's separate "bump on every access" LRU
    ///      timestamp - TryLoad/TryLoadStale deliberately do NOT bump it. Bumping on read would
    ///      keep a frequently-panned-back-to tile perpetually "fresh" even after mapy.cz's own
    ///      real data moved on, defeating the TTL. The eviction order this produces is closer to
    ///      "oldest-fetched-first" than true LRU-by-access - an acceptable simplification at this
    ///      cache's size (a few hundred KB per entry, capped at 500 entries total).
    ///
    /// Two source "kinds" ("vec" for the main vector tiles, "elev" for terrain-v1) share ONE
    /// eviction pool (same precedent as DiskTileCache already sharing one pool across its own
    /// different tile-scale variants, rather than splitting the budget per kind) - the kind is
    /// just a key-namespace prefix so a vector tile and an elevation tile at the same (z,x,y)
    /// never collide.
    ///
    /// Every public method blocks synchronously on its WinRT async calls, same convention
    /// DiskTileCache/RTTileStore/MapyHttpClient already use throughout this codebase - every
    /// caller (RTTileStore's tiered lookup, itself only ever called from RendererModule's
    /// background render tasks via IBackgroundRunner.Run) is already off the UI thread.
    /// </summary>
    internal static class SourceTileDiskCache
    {
        // Raised from 500 to 1000 (2026-09-10, explicit request) - raw .br4 source tiles are
        // small on disk too, so a bigger on-disk footprint here means fewer live network re-fetches
        // (a source-tile miss costs a real round trip to vectmap.mapy.cz/the proxy, unlike
        // DiskTileCache's own miss which just re-renders locally from this cache).
        private static int MaxDiskTiles { get { return 1000 * MapyCzWpClientRT.Core.CacheSizeSettings.Load(); } }
        private const string FolderName = "SourceTileCache";
        private const string IndexFileName = "_index.tsv";

        private static readonly object _lock = new object();
        private static StorageFolder _folder;
        private static Dictionary<string, long> _index; // key -> fetched-at ticks (UTC)
        private static bool _indexDirty;

        // Byte size of every entry, persisted as the index file's third column - see
        // CacheSizeLedger for why. Guarded by _lock, like _index.
        private static readonly CacheSizeLedger _sizes = new CacheSizeLedger();

        // Same race-guard as DiskTileCache's own _reading field (see its doc comment for the
        // full story) - Load's timestamp is only ever a fixed fetch time here (never bumped on
        // read, deliberately - see this class's own doc comment point 2), so it doesn't even need
        // updating on a hit, but the file itself can still be deleted out from under an in-flight
        // read by a concurrent Save()'s eviction without this.
        private static readonly HashSet<string> _reading = new HashSet<string>();

        // See DiskTileCache.Save's own throttle comment - same reasoning here.
        private const int IndexWriteEvery = 16;
        private static int _savesSinceIndexWrite;

        private static string Key(string kind, int z, long x, long y)
        {
            return kind + "_" + z + "_" + x + "_" + y;
        }

        private static StorageFolder Folder
        {
            get
            {
                if (_folder == null)
                {
                    _folder = ApplicationData.Current.LocalFolder
                        .CreateFolderAsync(FolderName, CreationCollisionOption.OpenIfExists)
                        .AsTask().Result;
                }
                return _folder;
            }
        }

        /// <summary>Same "build the key set from an actual folder enumeration, index file only
        /// supplies timestamps" approach as DiskTileCache.EnsureIndexLoadedLocked - see that
        /// method's own doc comment for why a key present on disk but missing from the index
        /// (crash, older build) just starts out with a fresh timestamp instead of being orphaned,
        /// and why this whole check has to happen before ANY GetFileAsync call.</summary>
        /// <summary>Loads the index FILE synchronously (one small read) and returns; the slow
        /// part - reconciling it against what is really in the folder - runs in the background.
        ///
        /// The old version enumerated the whole cache folder (Folder.GetFilesAsync, up to
        /// MaxDiskTiles files) INSIDE this lock on first use, so every concurrent lookup queued
        /// behind it. Moved off the lock 2026-11-12 while chasing a 30-40 s stall on the 3D
        /// terrain page - NOTE that stall turned out to be GetStats (below) holding this lock for
        /// its own much slower per-file walk while the Settings page was open, NOT this
        /// enumeration; this one's own cost was never isolated. It stays off the lock anyway,
        /// since there is no reason for lookups to wait on it.
        ///
        /// The enumeration exists for one reason - see StartReconcile: a file on disk but missing
        /// from the index (crash, older build) must not be orphaned forever - and that does not
        /// need to block lookups. Until it finishes the index is just the saved index file, which
        /// is exactly right in the overwhelmingly common case.</summary>
        private static void EnsureIndexLoadedLocked()
        {
            if (_index != null) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _index = new Dictionary<string, long>();

            try
            {
                var file = Folder.GetFileAsync(IndexFileName).AsTask().Result;
                string text = FileIO.ReadTextAsync(file).AsTask().Result;
                foreach (var line in text.Split('\n'))
                {
                    // key \t fetched-ticks [\t size-bytes]. The size column was added
                    // 2026-11-12; two-column lines from older builds still load, their size is
                    // measured once by BackfillSizes.
                    var parts = line.Trim().Split('\t');
                    long ticks, size;
                    if (parts.Length >= 2 && long.TryParse(parts[1], out ticks))
                    {
                        _index[parts[0]] = ticks;
                        if (parts.Length >= 3 && long.TryParse(parts[2], out size)) _sizes.Set(parts[0], size);
                    }
                }
            }
            catch
            {
                // No index yet (first run) or unreadable - Reconcile below fills it from the
                // folder, so the worst case is a few early misses that simply re-fetch.
            }

            System.Diagnostics.Debug.WriteLine("[SourceTileDiskCache] index file read: " + _index.Count +
                                               " entries in " + sw.ElapsedMilliseconds + " ms; folder reconcile continues in background");
            StartReconcile();
        }

        /// <summary>Background pass: enumerate the folder OUTSIDE the lock (that is the 30 s), then
        /// under the lock (briefly) add files the index does not know about and drop index entries
        /// whose file is gone.
        ///
        /// Race with Save(), which writes the file and THEN adds its key under the lock: a key
        /// saved after the enumeration began can be missing from the enumeration's snapshot. Only
        /// entries stamped BEFORE the pass started are eligible for removal, so a tile saved
        /// mid-pass is never mistaken for a stale entry.</summary>
        private static void StartReconcile()
        {
            long startedTicks = DateTime.UtcNow.Ticks;
            System.Threading.Tasks.Task.Run(async () =>
            {
                // Deferred past the initial map load - see DiskTileCache.StartReconcile.
                await System.Threading.Tasks.Task.Delay(30000);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var onDisk = new HashSet<string>();
                try
                {
                    foreach (var f in Folder.GetFilesAsync().AsTask().Result)
                    {
                        if (f.Name == IndexFileName) continue;
                        if (!f.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) continue;
                        onDisk.Add(f.Name.Substring(0, f.Name.Length - ".bin".Length));
                    }
                }
                catch
                {
                    // Enumeration failed - keep the index file's view. Correct-but-imperfect.
                    return;
                }
                long enumerateMs = sw.ElapsedMilliseconds;

                int added = 0, removed = 0;
                lock (_lock)
                {
                    foreach (var key in onDisk)
                    {
                        if (_index.ContainsKey(key)) continue;
                        _index[key] = startedTicks;      // unknown age: treat as fetched when the pass began
                        added++;
                    }

                    var stale = new List<string>();
                    foreach (var kv in _index)
                        if (kv.Value < startedTicks && !onDisk.Contains(kv.Key)) stale.Add(kv.Key);
                    foreach (var key in stale) { _index.Remove(key); _sizes.Remove(key); removed++; }

                    if (added > 0 || removed > 0) _indexDirty = true;
                }

                System.Diagnostics.Debug.WriteLine("[SourceTileDiskCache] background reconcile: " + onDisk.Count +
                                                   " files on disk, enumerated in " + enumerateMs + " ms; +" + added + " orphans, -" + removed + " stale");

                // Same background pass: measure any entry whose size isn't on record yet
                // (orphans just added above, or every entry of an index written before sizes
                // were stored). After the first run this finds nothing to do.
                BackfillSizes();
            });
        }

        /// <summary>Measures, ONCE, the size of every indexed entry that has none on record, then
        /// persists the index so it never has to be measured again. Runs on a background thread
        /// and does all its file I/O outside the lock - this is exactly the slow per-file
        /// property read the Settings page used to do on every visit, now paid once per install
        /// instead, and never in anyone's way.</summary>
        private static void BackfillSizes()
        {
            List<string> unknown;
            lock (_lock)
            {
                unknown = new List<string>();
                foreach (var key in _index.Keys) if (!_sizes.Contains(key)) unknown.Add(key);
            }
            if (unknown.Count == 0) return;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var measured = new Dictionary<string, long>();
            foreach (var key in unknown)
            {
                try
                {
                    var file = Folder.GetFileAsync(key + ".bin").AsTask().Result;
                    measured[key] = (long)file.GetBasicPropertiesAsync().AsTask().Result.Size;
                }
                catch
                {
                    // Evicted or missing since the snapshot - nothing to record.
                }
            }

            lock (_lock)
            {
                foreach (var kv in measured)
                    if (_index.ContainsKey(kv.Key) && !_sizes.Contains(kv.Key)) _sizes.Set(kv.Key, kv.Value);
                _indexDirty = true;
                SaveIndexLocked();
            }
            System.Diagnostics.Debug.WriteLine("[SourceTileDiskCache] size backfill: measured " + measured.Count + "/" + unknown.Count +
                                               " entries in " + sw.ElapsedMilliseconds + " ms (one-off)");
        }

        private static void SaveIndexLocked()
        {
            if (!_indexDirty) return;
            try
            {
                var sb = new System.Text.StringBuilder();
                foreach (var kv in _index)
                {
                    sb.Append(kv.Key).Append('\t').Append(kv.Value);
                    long size;
                    if (_sizes.TryGet(kv.Key, out size)) sb.Append('\t').Append(size);
                    sb.Append('\n');
                }
                var file = Folder.CreateFileAsync(IndexFileName, CreationCollisionOption.ReplaceExisting).AsTask().Result;
                FileIO.WriteTextAsync(file, sb.ToString()).AsTask().Wait();
                _indexDirty = false;
            }
            catch
            {
                // Best-effort - a stale/unwritten index just means slightly worse eviction/TTL
                // choices next launch, not corruption (the tile files are independent of it).
            }
        }

        /// <summary>Fresh-cache-hit lookup: returns null if absent OR older than maxAgeTicks (the
        /// caller's TTL cutoff), so an expired-but-present entry looks exactly like a miss here -
        /// use TryLoadStale for the "expired is still better than nothing" fallback path.</summary>
        public static byte[] TryLoad(string kind, int z, long x, long y, long maxAgeTicks)
        {
            return Load(kind, z, x, y, maxAgeTicks);
        }

        /// <summary>Same lookup with no age check at all - the network-failed fallback tier.
        /// Still a real miss (returns null) if the entry was never cached in the first place.</summary>
        public static byte[] TryLoadStale(string kind, int z, long x, long y)
        {
            return Load(kind, z, x, y, long.MaxValue);
        }

        private static byte[] Load(string kind, int z, long x, long y, long maxAgeTicks)
        {
            string key = Key(kind, z, x, y);

            // Miss check first, against the in-memory index, no file system call - see
            // DiskTileCache.TryLoad's own doc comment for exactly why a thrown-and-caught
            // GetFileAsync exception per miss is a real, measured perf cost on this platform.
            long fetchedAtTicks;
            lock (_lock)
            {
                EnsureIndexLoadedLocked();
                if (!_index.TryGetValue(key, out fetchedAtTicks)) return null;
                _reading.Add(key); // see this field's own doc comment
            }

            if (DateTime.UtcNow.Ticks - fetchedAtTicks > maxAgeTicks)
            {
                lock (_lock) { _reading.Remove(key); }
                return null;
            }

            try
            {
                // Deliberately outside the lock - distinct files, no collision, no reason to
                // serialize concurrent tile fetches against each other over one flash read.
                var file = Folder.GetFileAsync(key + ".bin").AsTask().Result;
                using (var stream = file.OpenReadAsync().AsTask().Result)
                using (var reader = new BinaryReader(stream.AsStreamForRead()))
                    return reader.ReadBytes((int)stream.Size);
            }
            catch (Exception ex)
            {
                // Logged with the real exception now (2026-09-11) - see DiskTileCache.TryLoad's
                // own comment on why a bare debugger first-chance notice isn't enough to diagnose
                // this. Index said the file was there but reading it failed either way - drop the
                // entry so the next lookup misses cheaply instead of throwing here again.
                System.Diagnostics.Debug.WriteLine("[SourceTileDiskCache] load failed for " + key + " - " + ex);
                lock (_lock) { _index.Remove(key); _sizes.Remove(key); }
                return null;
            }
            finally
            {
                lock (_lock) { _reading.Remove(key); }
            }
        }

        /// <summary>Saves a freshly-downloaded tile's raw bytes, evicting the oldest-fetched
        /// entries once the cap is exceeded (see this class's own doc comment for why "oldest
        /// fetched" rather than true LRU-by-access here). Callers don't wait on this - fire it
        /// after already returning the bytes to the caller that wanted them.</summary>
        public static void Save(string kind, int z, long x, long y, byte[] bytes)
        {
            if (bytes == null) return;
            string key = Key(kind, z, x, y);
            try
            {
                var file = Folder.CreateFileAsync(key + ".bin", CreationCollisionOption.ReplaceExisting).AsTask().Result;
                using (var stream = file.OpenAsync(FileAccessMode.ReadWrite).AsTask().Result)
                using (var writer = new BinaryWriter(stream.AsStreamForWrite()))
                {
                    writer.Write(bytes);
                    writer.Flush();
                }

                lock (_lock)
                {
                    EnsureIndexLoadedLocked();
                    _index[key] = DateTime.UtcNow.Ticks;
                    _sizes.Set(key, bytes.Length);
                    _indexDirty = true;
                    EvictIfNeededLocked();

                    if (++_savesSinceIndexWrite >= IndexWriteEvery)
                    {
                        _savesSinceIndexWrite = 0;
                        SaveIndexLocked();
                    }
                }
            }
            catch
            {
                // Best-effort - a failed write just means this tile gets re-fetched next time
                // it's wanted, nothing more.
            }
        }

        /// <summary>Wipes the whole disk cache - mirrors DiskTileCache.ClearAll, wired to the same
        /// Settings-page "clear cache" action.</summary>
        public static void ClearAll()
        {
            try
            {
                lock (_lock)
                {
                    var files = Folder.GetFilesAsync().AsTask().Result;
                    foreach (var f in files)
                        f.DeleteAsync().AsTask().Wait();
                    _index = new Dictionary<string, long>();
                    _sizes.Clear();
                    _indexDirty = false;
                }
            }
            catch
            {
                // Best-effort - worst case, old files linger unreachable on disk.
            }
        }

        /// <summary>Entry count + total bytes, for the Settings page's cache display. Answered
        /// from the in-memory index and size ledger - no file-system access at all (see
        /// CacheSizeLedger for the 40-second walk this replaces). Exact once every entry's size is
        /// on record; right after upgrading from an older index it briefly estimates the
        /// not-yet-measured ones at the average size.</summary>
        public static void GetStats(out int count, out long totalBytes)
        {
            lock (_lock)
            {
                EnsureIndexLoadedLocked();
                count = _index.Count;
                totalBytes = _sizes.EstimateTotal(_index.Count);
            }
        }

        private static void EvictIfNeededLocked()
        {
            if (_index.Count <= MaxDiskTiles) return;
            // Never pick a key a concurrent Load is currently mid-read on - see _reading's own
            // doc comment. Same soft-cap trade-off as DiskTileCache.EvictIfNeededLocked if every
            // over-the-cap entry happens to be in flight.
            var oldest = _index.Where(kv => !_reading.Contains(kv.Key))
                                .OrderBy(kv => kv.Value)
                                .Take(_index.Count - MaxDiskTiles)
                                .Select(kv => kv.Key)
                                .ToList();
            foreach (var key in oldest)
            {
                try
                {
                    var file = Folder.GetFileAsync(key + ".bin").AsTask().Result;
                    file.DeleteAsync().AsTask().Wait();
                }
                catch
                {
                    // Already gone, or a transient I/O error - either way drop it from the index
                    // below so it isn't retried forever.
                }
                _index.Remove(key);
                _sizes.Remove(key);
            }
        }
    }
}
