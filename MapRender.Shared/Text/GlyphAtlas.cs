using System.Collections.Generic;
using MapRender.Perf;

namespace MapRender.Text
{
    /// <summary>
    /// Caches (faceName, size, char) -&gt; GlyphMask - see PHONE-TEXT-RASTER-PLAN.md's Stage 1.
    /// Deliberately dumb: a plain Dictionary, no eviction. The plan's own memory estimate (~6
    /// faces x 20 sizes x ~140 chars x ~500 bytes ~= 8MB worst case, and only combos actually
    /// used ever get built) says this is affordable without LRU - add eviction if a real device
    /// measurement says otherwise, not before.
    ///
    /// Lives for the whole app session (one instance per LabelModule, not per rebuild) - a
    /// rebuild's whole point is that repeat road/trail names (very common - the same street
    /// crosses many tiles) hit this cache instead of re-rasterizing.
    /// </summary>
    public sealed class GlyphAtlas
    {
        private readonly IGlyphRasterizer _rasterizer;
        private readonly Dictionary<string, GlyphMask> _cache = new Dictionary<string, GlyphMask>();

        /// <summary>Guards _cache - see PHONE-LABEL-THREADING-PLAN.md's Stage 1. Get is called
        /// from LabelSurface.Rebuild's background rasterization pass, and LabelSurface does NOT
        /// cancel a still-running background pass when a newer rebuild supersedes it (it only
        /// discards the STALE RESULT at commit time via its own generation check) - so two
        /// rebuilds started close together (a debounce restart while the first is still
        /// rasterizing) can genuinely have two threads calling Get concurrently today, an
        /// unguarded Dictionary read+write race that predates this plan's threading work
        /// entirely.</summary>
        private readonly object _cacheLock = new object();

        public GlyphAtlas(IGlyphRasterizer rasterizer)
        {
            _rasterizer = rasterizer;
        }

        public int CachedCount { get { lock (_cacheLock) return _cache.Count; } }

        public GlyphMask Get(string faceName, float size, char ch)
        {
            string key = (faceName ?? "") + "|" + size + "|" + ch;
            GlyphMask mask;
            lock (_cacheLock)
            {
                if (_cache.TryGetValue(key, out mask))
                {
                    PerfCounters.Increment("Labels.Atlas.Hit");
                    return mask;
                }
            }

            // Rasterize deliberately runs OUTSIDE the lock - it's the expensive part (DirectWrite
            // call), and two threads racing to rasterize the SAME cold glyph concurrently just
            // means one of their results gets thrown away below, not a correctness problem. Only
            // the dictionary access itself needs the lock.
            using (PerfCounters.Time("Labels/CurvedRaster/GlyphMiss", onUiThread: false))
                mask = _rasterizer.Rasterize(faceName, size, ch) ?? GlyphMask.Empty;
            PerfCounters.Increment("Labels.Atlas.Miss");
            lock (_cacheLock) _cache[key] = mask;
            return mask;
        }

        public float MeasureAdvance(string faceName, float size, char prev, char ch)
        {
            return _rasterizer.MeasureAdvance(faceName, size, prev, ch);
        }
    }
}
