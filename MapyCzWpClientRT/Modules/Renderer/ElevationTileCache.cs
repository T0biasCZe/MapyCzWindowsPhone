using System.Collections.Generic;

namespace MapyCzWpClientRT.Modules.Renderer
{
    /// <summary>
    /// In-memory cache of DECODED-AND-DOWNSCALED elevation tiles, keyed by "{tileZoom}_{ex}_{ey}"
    /// (same key shape HillshadeModule already uses for its active-tile tracking). Exists to fix
    /// a real, measured cost: Hillshade/Decode (the raw PNG-bytes-to-pixels decode, unaware of
    /// the elevation encoding) was the single biggest substep in a real device perf log - 45% of
    /// total hillshade compute, ~77ms average for one ~516x516 elevation tile - and every
    /// rotation reshade re-decoded the SAME PNG from scratch even though its content never
    /// changes (only the sun direction does). See HillshadeBaker.ShadeElevationTile's own doc
    /// comment for how the cached entry is built (decode once, downscale in real elevation-meter
    /// space, re-encode to the same packed-RGB byte layout the GPU shader already expects) -
    /// this class only stores/evicts the result, it has no elevation-domain knowledge itself.
    ///
    /// Small entry count cap, not a byte budget - RAM is the scarce resource on this phone class
    /// (not the ~1150 tiles across the whole bundled area DiskTileCache's own 500-tile disk cap
    /// budgets for). One entry at the (fixed, post-downscale) target resolution is
    /// ElevationTileCache.Entry.Width * Height * 4 bytes - 256x256 = 256KB.
    ///
    /// MaxEntries was originally 24, sized on an assumption ("HillshadeModule's own active-tile
    /// count is already small, a handful at once") that real device perf logs later disproved: a
    /// single rotation-reshade batch was observed touching 14-27 active elevation tiles at once
    /// (a rotated viewport's AABB-widened coverage - see HillshadeModule.RecomputeGrid's own
    /// doc comment - genuinely needs that many at some rotation angles), so a 24-entry cache was
    /// smaller than the working set it was meant to hold: LRU eviction was pushing out tiles
    /// decoded moments earlier WITHIN THE SAME reshade batch, before they could ever be reused -
    /// measured at a ~24% cache hit rate despite the user deliberately rotating repeatedly to
    /// reuse the same tiles. Raised to comfortably exceed the observed high-water mark with
    /// headroom; 64 entries is still only a ~16MB ceiling, trivial next to DiskTileCache's own
    /// on-disk budget.
    /// </summary>
    internal static class ElevationTileCache
    {
        private const int MaxEntries = 64;

        internal struct Entry
        {
            public int Width;
            public int Height;
            public byte[] Rgba;

            /// <summary>Overlap border width, in THIS entry's own (possibly downscaled) pixel
            /// units - proportionally scaled alongside the resample so RasterLayerSource.Overlap
            /// (a constant in the ORIGINAL PNG's pixel space) still yields the correct core
            /// UV rect (coreU0/coreV0/coreSpanU/coreSpanV) regardless of which resolution this
            /// particular entry ended up at. See HillshadeBaker's downscale helper.</summary>
            public double OverlapPx;
        }

        private static readonly Dictionary<string, Entry> _cache = new Dictionary<string, Entry>();
        private static readonly List<string> _order = new List<string>(); // most-recently-used at the end, same LRU shape as DiskTileCache's in-memory index
        private static readonly object _lock = new object();

        public static bool TryGet(string key, out Entry entry)
        {
            lock (_lock)
            {
                if (_cache.TryGetValue(key, out entry))
                {
                    _order.Remove(key);
                    _order.Add(key);
                    return true;
                }
                return false;
            }
        }

        public static void Put(string key, Entry entry)
        {
            lock (_lock)
            {
                if (!_cache.ContainsKey(key)) _order.Add(key);
                else _order.Remove(key);
                _order.Add(key);
                _cache[key] = entry;

                while (_order.Count > MaxEntries)
                {
                    string oldest = _order[0];
                    _order.RemoveAt(0);
                    _cache.Remove(oldest);
                }
            }
        }
    }
}
