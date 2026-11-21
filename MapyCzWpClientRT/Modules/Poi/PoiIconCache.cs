using System;
using System.Globalization;
using MapyCzWpClientRT.Modules.Renderer;
using MapyCzWpSqliteSpike;

namespace MapyCzWpClientRT.Modules.Poi
{
    /// <summary>
    /// PHONE-POI-PLAN Stage 2 - disk cache for the two POI asset kinds that are NOT block/viewport dependent and rarely change, so they get their own rows
    /// separate from PoiGridCache's 7-day POI-DATA freshness TTL:
    ///
    ///   - The icon CATALOG (typeId -&gt; icon URL, via MapRender.Poi.PoiIconCatalog) - one startup-once, rarely-changing table. Cached indefinitely; only
    ///     re-fetched if missing or found unusable (TypeCount==0).
    ///   - Individual icon PNG bytes, keyed by (iconId, scale) - small, highly reused, effectively static images. Cached indefinitely.
    ///
    /// Storage: rows of the shared poi.mcdb (<see cref="TileDb"/>): the catalog is group 2 ("c:catalog"), icons are group 1 ("i:{iconId}_{scale}") capped at
    /// MaxIconEntries by LRU - purely a hygiene cap, not expected to bind given how few distinct icons a real POI dataset has.
    /// </summary>
    internal static class PoiIconCache
    {
        private const string CatalogKey = "c:catalog";
        private const int CatalogGroup = 2;
        private const int IconGroup = 1;
        private const int MaxIconEntries = 200;

        // ----- Catalog -----

        public static byte[] TryLoadCatalogBytes()
        {
            try
            {
                TileStore store = TileDb.Get(StoreKind.Small);
                return store == null ? null : store.Get(CatalogKey, 0, false);
            }
            catch (Exception) { return null; }     // not cached yet, or unreadable - caller re-fetches
        }

        public static void SaveCatalogBytes(byte[] frpcBytes)
        {
            if (frpcBytes == null) return;
            try
            {
                TileStore store = TileDb.Get(StoreKind.Small);
                if (store != null) store.Put(CatalogKey, CatalogGroup, DateTime.UtcNow.Ticks, frpcBytes, 0);
            }
            catch (Exception)
            {
                // Best-effort - a failed write just means the catalog gets re-fetched next launch.
            }
        }

        // ----- Individual icon PNGs -----

        private static string IconKey(long iconId, double scale)
        {
            return "i:" + iconId.ToString(CultureInfo.InvariantCulture) + "_" + Math.Round(scale * 10);
        }

        public static byte[] TryLoadIcon(long iconId, double scale)
        {
            try
            {
                TileStore store = TileDb.Get(StoreKind.Small);
                return store == null ? null : store.Get(IconKey(iconId, scale), 0, true);
            }
            catch (Exception) { return null; }
        }

        public static void SaveIcon(long iconId, double scale, byte[] pngBytes)
        {
            if (pngBytes == null) return;
            try
            {
                TileStore store = TileDb.Get(StoreKind.Small);
                if (store != null) store.Put(IconKey(iconId, scale), IconGroup, DateTime.UtcNow.Ticks, pngBytes, MaxIconEntries);
            }
            catch (Exception)
            {
                // Pure optimisation - a failed write just means this icon re-fetches next time.
            }
        }
    }
}
