using System;
using MapyCzWpClientRT.Modules.Renderer;
using MapyCzWpSqliteSpike;

namespace MapyCzWpClientRT.Modules.Poi
{
    /// <summary>
    /// PHONE-POI-PLAN Stage 2 - disk cache of raw /poiagg FRPC response bytes, keyed by GRID-ALIGNED BLOCK, not by viewport - "{zoom}_{blockX}_{blockY}",
    /// where blockX/Y are tile x/y at that zoom right-shifted by 2 (a 4x4-tile-aligned block). zoom is the LIVE DISPLAY ZOOM the block was requested at
    /// (PoiModule.RecomputeGrid's doc comment covers why: real /poiagg density varies a lot by zoom), so a display-zoom change naturally invalidates the old
    /// zoom's keys. Grid alignment means a POI belongs to exactly one block by construction.
    ///
    /// Storage: rows of the shared poi.mcdb (<see cref="TileDb"/>), group 0, key prefix "g:". Plain LRU (reads count as a use) capped at MaxEntries, PLUS a
    /// freshness TTL a tile cache doesn't need: POI data can change (new/closed businesses), so a row older than MaxAge is treated as a miss and re-fetched
    /// even though it is still stored - the row's "fetched at" stamp is separate from its "last used" clock (reusing last-used for staleness too would let a
    /// frequently-revisited block serve arbitrarily old data forever).
    /// </summary>
    internal static class PoiGridCache
    {
        /// <summary>Small payloads (a few KB of FRPC bytes each) - the cap is about not accumulating unbounded stale blocks, not a disk budget.</summary>
        private const int MaxEntries = 300;
        private const int Group = 0;
        private const string Prefix = "g:";

        /// <summary>The primary invalidation mechanism for this cache - ~1 week, per the approved plan.</summary>
        private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

        public static string Key(int zoom, long blockX, long blockY)
        {
            return Key(zoom, blockX, blockY, MapyCzWpClientRT.Core.MapStyleSettings.Current.PoiMapsetId);
        }

        /// <summary>The block key for one POI set; set 3 (tourist) keeps the original key so its cache stays valid.</summary>
        public static string Key(int zoom, long blockX, long blockY, int mapsetId)
        {
            return zoom + "_" + blockX + "_" + blockY + (mapsetId == 3 ? "" : "_m" + mapsetId);
        }

        /// <summary>Returns the cached raw FRPC response bytes for this block, or null on a miss - "not cached", "older than MaxAge" and "read failed" are
        /// all treated identically (a graceful miss), so callers always just re-fetch on null.</summary>
        public static byte[] TryLoad(string key)
        {
            try
            {
                TileStore store = TileDb.Get(StoreKind.Small);
                if (store == null) return null;
                return store.Get(Prefix + key, DateTime.UtcNow.Ticks - MaxAge.Ticks, true);
            }
            catch (Exception) { return null; }
        }

        /// <summary>Saves a freshly-fetched block's raw response bytes: fresh again (fetched-at) and just used.</summary>
        public static void Save(string key, byte[] responseBytes)
        {
            if (responseBytes == null) return;
            try
            {
                TileStore store = TileDb.Get(StoreKind.Small);
                if (store != null) store.Put(Prefix + key, Group, DateTime.UtcNow.Ticks, responseBytes, MaxEntries);
            }
            catch (Exception)
            {
                // Pure optimisation - a failed write just means this block re-fetches next time it's wanted.
            }
        }
    }
}
