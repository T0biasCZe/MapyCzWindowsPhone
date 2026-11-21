using System;
using MapyCzWpSqliteSpike;

namespace MapyCzWpClientRT.Modules.Renderer
{
    /// <summary>
    /// Persists RAW SOURCE BYTES fetched live from vectmap.mapy.cz (main ".br4" vector tiles, "terrain-v1" elevation PNGs, sprites, raster layers - see
    /// RTTileStore's tiered lookups) in the SQLite database source.mcdb (<see cref="TileDb"/>, 16 KB pages), so a tile only needs to be downloaded once per
    /// its whole TTL window instead of on every app launch/pan-back.
    ///
    /// A DIFFERENT cache from DiskTileCache: that one stores DECODED, SCALE-BAKED PIXELS (cheap to regenerate from source data, expensive to recompute from
    /// scratch); this stores the SOURCE BYTES a network round trip actually buys (cheap to turn into pixels locally, expensive to re-download). Differences:
    ///
    ///   1. A TTL, not just an eviction cap - source data can genuinely go stale, so TryLoad refuses a row older than the caller's maxAge even if it's
    ///      still stored. TryLoadStale is the deliberate escape hatch for "the live fetch just failed, an old tile beats a blank one".
    ///   2. The row's "fetched at" stamp is the TTL clock; reads deliberately do NOT count as a use for eviction (the eviction order is "oldest stored
    ///      first"), as before, so a frequently re-read tile cannot stay fresh past mapy.cz's own data.
    ///
    /// The kinds ("vec", "elev", "sym_...", "rl:...") share ONE eviction pool (1000 x the user's cache-size multiplier rows); the kind is a key prefix.
    /// Every public method blocks on file I/O - callers are background tile tasks.
    /// </summary>
    internal static class SourceTileDiskCache
    {
        private static int MaxDiskTiles { get { return 1000 * MapyCzWpClientRT.Core.CacheSizeSettings.Load(); } }

        private static string Key(string kind, int z, long x, long y)
        {
            return kind + "_" + z + "_" + x + "_" + y;
        }

        /// <summary>Fresh-cache-hit lookup: returns null if absent OR older than maxAgeTicks (the caller's TTL cutoff), so an expired-but-present row looks
        /// exactly like a miss here - use TryLoadStale for the "expired is still better than nothing" fallback path.</summary>
        public static byte[] TryLoad(string kind, int z, long x, long y, long maxAgeTicks)
        {
            return Load(kind, z, x, y, maxAgeTicks);
        }

        /// <summary>Same lookup with no age check at all - the network-failed fallback tier. Still a real miss (null) if it was never cached.</summary>
        public static byte[] TryLoadStale(string kind, int z, long x, long y)
        {
            return Load(kind, z, x, y, long.MaxValue);
        }

        private static byte[] Load(string kind, int z, long x, long y, long maxAgeTicks)
        {
            TileStore store = TileDb.Get(StoreKind.Source);
            if (store == null) return null;
            try
            {
                // Fresh when fetchedAt >= now - maxAge.
                long cutoff = 0;
                if (maxAgeTicks != long.MaxValue)
                {
                    cutoff = DateTime.UtcNow.Ticks - maxAgeTicks;
                    if (cutoff < 0) cutoff = 0;
                }
                return store.Get(Key(kind, z, x, y), cutoff, false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[SourceTileDiskCache] load failed for " + Key(kind, z, x, y) + " - " + ex);
                return null;
            }
        }

        /// <summary>Saves a freshly-downloaded tile's raw bytes, evicting the oldest stored rows once the cap is exceeded. Callers don't wait on this.</summary>
        public static void Save(string kind, int z, long x, long y, byte[] bytes)
        {
            if (bytes == null) return;
            try
            {
                TileStore store = TileDb.Get(StoreKind.Source);
                if (store == null) return;
                store.Put(Key(kind, z, x, y), 0, DateTime.UtcNow.Ticks, bytes, MaxDiskTiles);
            }
            catch
            {
                // Best-effort - a failed write just means this tile gets re-fetched next time it's wanted.
            }
        }

        /// <summary>Wipes the whole cache (the database file is deleted and recreated) - wired to the Settings page's "clear cache" action.</summary>
        public static void ClearAll()
        {
            try
            {
                TileStore store = TileDb.Get(StoreKind.Source);
                if (store != null) store.Clear();
            }
            catch
            {
                // Best-effort.
            }
        }

        /// <summary>Entry count + total payload bytes for the Settings page (kept in memory by the store, no I/O).</summary>
        public static void GetStats(out int count, out long totalBytes)
        {
            count = 0;
            totalBytes = 0;
            TileStore store = TileDb.Get(StoreKind.Source);
            if (store == null) return;
            count = store.Count;
            totalBytes = store.Bytes;
        }
    }
}
