using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Windows.Storage;

namespace MapyCzWpClientRT.Modules.Poi
{
    /// <summary>
    /// PHONE-POI-PLAN Stage 2 - disk cache of raw /poiagg FRPC response bytes, keyed by
    /// GRID-ALIGNED BLOCK, not by viewport - "{zoom}_{blockX}_{blockY}", where blockX/Y are tile
    /// x/y at that zoom right-shifted by 2 (a 4x4-tile-aligned block, per the approved plan's own
    /// explicit ask). zoom is the LIVE DISPLAY ZOOM the block was requested at, not a fixed grid
    /// zoom - PoiModule.RecomputeGrid's own doc comment covers why: real /poiagg density varies a
    /// lot by zoom (13 markers at zoom 16 vs 34 at zoom 17 for the same real area, per
    /// PoiLookupOptions.ZoomCorrection's own measured table), so pinning every request to one
    /// fixed zoom silently hid every POI that only appears in a denser answer. Including zoom in
    /// the key is what makes that safe: a display-zoom change naturally invalidates the old
    /// zoom's block keys as PoiModule's own wanted-block set moves on, with no separate
    /// eviction/ClearAll needed here. Grid alignment (within one zoom) means a POI belongs to
    /// exactly one block by
    /// construction: no per-viewport bbox drift re-fetching the same ground on every pan, and no
    /// risk of a POI near a naive bbox edge appearing/disappearing/duplicating across two
    /// overlapping fetches.
    ///
    /// Same StorageFolder/in-memory-index/LRU shape as Modules/Renderer/DiskTileCache.cs (see
    /// that class's own doc comment for the "check the index before any GetFileAsync call"
    /// lesson - a miss there throws, and a thrown+caught exception per miss was a measured real
    /// cost on this platform), PLUS a freshness TTL DiskTileCache doesn't need: POI data can
    /// genuinely change (new/closed businesses), unlike static tile pixels, so an entry older
    /// than MaxAge is treated as a miss and re-fetched even though it's still present on disk -
    /// tracked as a SEPARATE "fetched at" timestamp from the LRU "last used" timestamp
    /// (reusing last-used for staleness too would let a frequently-revisited block serve
    /// arbitrarily old data forever, defeating the whole point of the TTL).
    /// </summary>
    internal static class PoiGridCache
    {
        /// <summary>Small payloads (a few KB of FRPC bytes each, nothing like tile pixel data) -
        /// this cap is about not accumulating unbounded stale blocks across a long-lived app
        /// session/install, not a RAM/disk budget concern the way DiskTileCache's 500-tile cap
        /// is.</summary>
        private const int MaxEntries = 300;

        private const string FolderName = "PoiCache";
        private const string IndexFileName = "_index.tsv";

        /// <summary>The primary invalidation mechanism for this cache - see class doc comment.
        /// ~1 week, per the approved plan.</summary>
        private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

        private static readonly object _lock = new object();
        private static StorageFolder _folder;

        private struct IndexEntry
        {
            public long LastUsedTicks;
            public long FetchedAtTicks;
        }
        private static Dictionary<string, IndexEntry> _index;
        private static bool _indexDirty;
        private const int IndexWriteEvery = 8;
        private static int _savesSinceIndexWrite;

        public static string Key(int zoom, long blockX, long blockY)
        {
            return Key(zoom, blockX, blockY, MapyCzWpClientRT.Core.MapStyleSettings.Current.PoiMapsetId);
        }

        /// <summary>The block key for one POI set; set 3 (tourist) keeps the original key so its cache stays valid.</summary>
        public static string Key(int zoom, long blockX, long blockY, int mapsetId)
        {
            return zoom + "_" + blockX + "_" + blockY + (mapsetId == 3 ? "" : "_m" + mapsetId);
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

        /// <summary>Builds the in-memory key set from an actual folder enumeration (not just the
        /// index file) - same reasoning as DiskTileCache.EnsureIndexLoadedLocked: a lost/corrupt
        /// index file must not orphan real cached files. A key found on disk but missing from the
        /// index file gets FetchedAtTicks=0, which simply makes it look maximally stale (a
        /// one-time unnecessary re-fetch), not orphaned or wrongly trusted.</summary>
        private static void EnsureIndexLoadedLocked()
        {
            if (_index != null) return;
            _index = new Dictionary<string, IndexEntry>();

            var fromFile = new Dictionary<string, IndexEntry>();
            try
            {
                var file = Folder.GetFileAsync(IndexFileName).AsTask().Result;
                string text = FileIO.ReadTextAsync(file).AsTask().Result;
                foreach (var line in text.Split('\n'))
                {
                    var parts = line.Trim().Split('\t');
                    long lastUsed, fetchedAt;
                    if (parts.Length == 3 && long.TryParse(parts[1], out lastUsed) && long.TryParse(parts[2], out fetchedAt))
                        fromFile[parts[0]] = new IndexEntry { LastUsedTicks = lastUsed, FetchedAtTicks = fetchedAt };
                }
            }
            catch
            {
                // No index yet (first run) or unreadable - every key found below just looks
                // maximally stale, costing at worst one extra re-fetch per key.
            }

            try
            {
                long now = DateTime.UtcNow.Ticks;
                foreach (var f in Folder.GetFilesAsync().AsTask().Result)
                {
                    if (f.Name == IndexFileName) continue;
                    if (!f.Name.EndsWith(".poi", StringComparison.OrdinalIgnoreCase)) continue;
                    string key = f.Name.Substring(0, f.Name.Length - ".poi".Length);
                    IndexEntry entry;
                    _index[key] = fromFile.TryGetValue(key, out entry)
                        ? entry
                        : new IndexEntry { LastUsedTicks = now, FetchedAtTicks = 0 };
                }
            }
            catch
            {
                // Enumeration failed - leave the index empty. Every lookup then misses and
                // re-fetches, which is correct-but-slow rather than wrong.
            }
        }

        private static void SaveIndexLocked()
        {
            if (!_indexDirty) return;
            try
            {
                var sb = new System.Text.StringBuilder();
                foreach (var kv in _index)
                    sb.Append(kv.Key).Append('\t').Append(kv.Value.LastUsedTicks).Append('\t').Append(kv.Value.FetchedAtTicks).Append('\n');
                var file = Folder.CreateFileAsync(IndexFileName, CreationCollisionOption.ReplaceExisting).AsTask().Result;
                FileIO.WriteTextAsync(file, sb.ToString()).AsTask().Wait();
                _indexDirty = false;
            }
            catch
            {
                // Best-effort - a stale/unwritten index just means slightly worse eviction/TTL
                // bookkeeping next launch, not corruption (the .poi files are independent of it).
            }
        }

        /// <summary>Returns the cached raw FRPC response bytes for this block, or null on a miss
        /// - "not cached", "present but older than MaxAge", and "read failed" are all treated
        /// identically (a graceful miss, see class doc comment), so callers always just re-fetch
        /// on null without needing to distinguish why.</summary>
        public static byte[] TryLoad(string key)
        {
            lock (_lock)
            {
                EnsureIndexLoadedLocked();
                IndexEntry entry;
                if (!_index.TryGetValue(key, out entry)) return null;
                if (DateTime.UtcNow.Ticks - entry.FetchedAtTicks > MaxAge.Ticks) return null; // stale - treat as a miss
            }

            try
            {
                // Deliberately OUTSIDE the lock - same reasoning as DiskTileCache.TryLoad: each
                // block has its own file, so concurrent reads can't collide, and holding a single
                // global lock across an I/O read would serialize unrelated block fetches for no
                // reason.
                var file = Folder.GetFileAsync(key + ".poi").AsTask().Result;
                byte[] bytes;
                using (var stream = file.OpenReadAsync().AsTask().Result)
                using (var reader = new BinaryReader(stream.AsStreamForRead()))
                    bytes = reader.ReadBytes((int)stream.Size);

                lock (_lock)
                {
                    var entry = _index[key];
                    entry.LastUsedTicks = DateTime.UtcNow.Ticks;
                    _index[key] = entry;
                    _indexDirty = true;
                }
                return bytes;
            }
            catch
            {
                // Index said the file was there but reading it failed - drop the entry so the
                // next lookup misses cheaply instead of throwing here again.
                lock (_lock) { _index.Remove(key); }
                return null;
            }
        }

        /// <summary>Saves a freshly-fetched block's raw response bytes, resetting BOTH timestamps
        /// - this block is now fresh again (FetchedAtTicks) and was just used (LastUsedTicks).</summary>
        public static void Save(string key, byte[] responseBytes)
        {
            try
            {
                var file = Folder.CreateFileAsync(key + ".poi", CreationCollisionOption.ReplaceExisting).AsTask().Result;
                using (var stream = file.OpenAsync(FileAccessMode.ReadWrite).AsTask().Result)
                using (var writer = new BinaryWriter(stream.AsStreamForWrite()))
                {
                    writer.Write(responseBytes);
                    writer.Flush();
                }

                lock (_lock)
                {
                    EnsureIndexLoadedLocked();
                    long now = DateTime.UtcNow.Ticks;
                    _index[key] = new IndexEntry { LastUsedTicks = now, FetchedAtTicks = now };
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
                // Pure optimization - a failed write just means this block re-fetches next time
                // it's wanted, nothing more.
            }
        }

        private static void EvictIfNeededLocked()
        {
            if (_index.Count <= MaxEntries) return;
            var oldest = _index.OrderBy(kv => kv.Value.LastUsedTicks)
                                .Take(_index.Count - MaxEntries)
                                .Select(kv => kv.Key)
                                .ToList();
            foreach (var key in oldest)
            {
                try
                {
                    var file = Folder.GetFileAsync(key + ".poi").AsTask().Result;
                    file.DeleteAsync().AsTask().Wait();
                }
                catch
                {
                    // Already gone, or a transient I/O error - drop it from the index below
                    // either way so it isn't retried forever.
                }
                _index.Remove(key);
            }
        }
    }
}
