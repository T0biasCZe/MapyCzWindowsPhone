using System.Collections.Generic;

namespace MapyCzWpClientRT.Modules.Renderer
{
    /// <summary>
    /// Per-entry byte sizes and their running total for an on-disk cache, so "how big is the
    /// cache?" is a lookup instead of a file-system walk. Shared by DiskTileCache and
    /// SourceTileDiskCache.
    ///
    /// Why it exists: the Settings page shows each cache's size, and both caches used to
    /// produce that by listing every file and asking WinRT for each one's size - ~40 ms per file,
    /// so ~40 s for a full cache, done every time Settings opened (and, until 2026-11-12, while
    /// holding the cache's lock, which stalled every tile lookup in the app behind it). The cache
    /// itself never needs sizes - lookups use the key index and eviction is by entry COUNT - so
    /// this is purely for that display. The size is known for free at save time, gets written
    /// into the index file as a third column, and is never measured from disk again.
    ///
    /// NOT thread-safe on its own: every call must be made under the owning cache's lock, the
    /// same lock that guards its key index, so the two can never disagree.
    /// </summary>
    internal sealed class CacheSizeLedger
    {
        private readonly Dictionary<string, long> _sizes = new Dictionary<string, long>();

        public long KnownTotalBytes { get; private set; }
        public int KnownCount { get { return _sizes.Count; } }

        public bool Contains(string key)
        {
            return _sizes.ContainsKey(key);
        }

        public bool TryGet(string key, out long bytes)
        {
            return _sizes.TryGetValue(key, out bytes);
        }

        public void Set(string key, long bytes)
        {
            long old;
            if (_sizes.TryGetValue(key, out old)) KnownTotalBytes -= old;
            _sizes[key] = bytes;
            KnownTotalBytes += bytes;
        }

        public void Remove(string key)
        {
            long old;
            if (!_sizes.TryGetValue(key, out old)) return;
            KnownTotalBytes -= old;
            _sizes.Remove(key);
        }

        public void Clear()
        {
            _sizes.Clear();
            KnownTotalBytes = 0;
        }

        /// <summary>Total for <paramref name="entryCount"/> entries. Exact once every entry's size
        /// is known; until then (only right after upgrading from an index without sizes, while
        /// the one-off background backfill is still measuring) the unknown entries are counted at
        /// the average of the known ones.</summary>
        public long EstimateTotal(int entryCount)
        {
            int unknown = entryCount - _sizes.Count;
            if (unknown <= 0 || _sizes.Count == 0) return KnownTotalBytes;
            return KnownTotalBytes + KnownTotalBytes / _sizes.Count * unknown;
        }
    }
}
