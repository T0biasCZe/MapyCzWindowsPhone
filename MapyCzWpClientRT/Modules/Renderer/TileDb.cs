using System;
using System.Threading;
using MapyCzWpSqliteSpike;
using MapyCzWpClientRT.Terrain3D;

namespace MapyCzWpClientRT.Modules.Renderer
{
    internal enum StoreKind
    {
        /// <summary>Rendered tiles (pixels + label candidates), ~90 KB rows.</summary>
        Rendered = 0,
        /// <summary>Raw source bytes: .br4 vector tiles, terrain PNGs, sprites (~12 KB median).</summary>
        Source = 1,
        /// <summary>POI blocks, POI icons and the icon catalog (small rows).</summary>
        Small = 2,
    }

    /// <summary>
    /// The three SQLite databases that hold every disk cache (br4-research/PHONE-SHARED-CACHE-PROGRESS.md for the measurements behind this layout):
    /// rendered_v{N}.mcdb (32 KB pages), source.mcdb (16 KB pages), poi.mcdb (4 KB pages), in <see cref="CacheRoot"/>'s folder - the shared
    /// Documents\MapyCzCache when it is available, so other apps built on the same library share the cache.
    ///
    /// A database file is exclusive while open (one process at a time). This class opens each one lazily on first use, flushes the open write batch every
    /// couple of seconds, and closes them all when the app is suspended (<see cref="CloseAll"/>) so that another app can take over; the next use reopens.
    /// When a file cannot be opened (another app has it, no space ...) the store is null for a few seconds and the caches simply behave as empty and
    /// unwritable - the map keeps working, it just fetches and renders again.
    /// </summary>
    internal static class TileDb
    {
        private sealed class Slot
        {
            public string FileName;
            public int PageSize, CacheKB;
            public TileStore Store;
            public long RetryAfterMs;           // Environment.TickCount64 is not in this profile: Stopwatch-based, see Now()
        }

        private static readonly object _lock = new object();
        private static readonly Slot[] _slots =
        {
            new Slot { FileName = "rendered_" + DiskTileCache.VersionFolder + ".mcdb", PageSize = 32768, CacheKB = 3072 },
            new Slot { FileName = "source.mcdb", PageSize = 16384, CacheKB = 2048 },
            new Slot { FileName = "poi.mcdb", PageSize = 4096, CacheKB = 1024 },
        };
        private static readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private static Timer _flushTimer;
        private const int RetryMs = 5000;
        private const int FlushEveryMs = 2000;

        private static long Now() { return _clock.ElapsedMilliseconds; }

        /// <summary>The store, opened on first use; null when it cannot be opened right now. Blocking: background threads only.</summary>
        public static TileStore Get(StoreKind kind)
        {
            Slot s = _slots[(int)kind];
            TileStore st = s.Store;
            if (st != null) return st;
            lock (_lock)
            {
                if (s.Store != null) return s.Store;
                if (Now() < s.RetryAfterMs) return null;
                try
                {
                    var store = new TileStore();
                    if (store.Open(CacheRoot.Root, s.FileName, s.PageSize, s.CacheKB))
                    {
                        s.Store = store;
                        Terrain3DLog.Write("cache db " + s.FileName + ": " + store.Status + ", " + store.Count + " rows, " + (store.Bytes / 1048576.0).ToString("0.0") +
                                           " MB (" + CacheRoot.Description + ")");
                        if (_flushTimer == null) _flushTimer = new Timer(delegate { FlushAll(); }, null, FlushEveryMs, FlushEveryMs);
                        return store;
                    }
                    Terrain3DLog.Write("cache db " + s.FileName + " not available: " + store.Status);
                    store.Dispose();
                }
                catch (Exception ex) { Terrain3DLog.Write("cache db " + s.FileName + " failed to open: " + ex.GetType().Name + ": " + ex.Message); }
                s.RetryAfterMs = Now() + RetryMs;
                return null;
            }
        }

        /// <summary>Commits every open write batch (timer, and before the app goes away).</summary>
        public static void FlushAll()
        {
            foreach (Slot s in _slots)
            {
                TileStore st = s.Store;
                if (st == null) continue;
                try { st.Flush(); } catch (Exception) { }
            }
        }

        /// <summary>Commits and closes every database (app suspending): releases the exclusive files so another app can use the shared cache.</summary>
        public static void CloseAll()
        {
            lock (_lock)
            {
                foreach (Slot s in _slots)
                {
                    TileStore st = s.Store;
                    if (st == null) continue;
                    s.Store = null;
                    try { st.Close(); st.Dispose(); } catch (Exception) { }
                }
            }
        }
    }
}
