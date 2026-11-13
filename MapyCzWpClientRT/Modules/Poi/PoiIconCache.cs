using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Windows.Storage;

namespace MapyCzWpClientRT.Modules.Poi
{
    /// <summary>
    /// PHONE-POI-PLAN Stage 2 - disk cache for the two POI asset kinds that are NOT block/viewport
    /// dependent and rarely change, so they get their own cache separate from PoiGridCache's
    /// 7-day POI-DATA freshness TTL:
    ///
    ///   - The icon CATALOG (typeId -&gt; icon URL, via MapRender.Poi.PoiIconCatalog) - one
    ///     startup-once, rarely-changing table per that class's own doc comment. Cached
    ///     indefinitely; only re-fetched if missing or found unusable (TypeCount==0, per
    ///     PoiIconCatalog's own "0 means the catalog is unusable" contract).
    ///   - Individual icon PNG bytes, keyed by (iconId, scale) - small, highly reused (one per
    ///     typeId, and many typeIds share an icon), effectively static images. Cached
    ///     indefinitely, same reasoning.
    ///
    /// Same StorageFolder/in-memory-index/LRU shape as DiskTileCache/PoiGridCache (see either's
    /// doc comment for the "check the index before any GetFileAsync call" lesson this still
    /// follows), just without a freshness TTL - eviction here is purely a hygiene cap, not
    /// expected to ever really bind given how few distinct icons a real POI dataset has.
    /// </summary>
    internal static class PoiIconCache
    {
        private const string FolderName = "PoiIconCache";
        private const string CatalogFileName = "catalog.frpc";
        private const string IndexFileName = "_index.tsv";
        private const int MaxIconEntries = 200;

        private static readonly object _lock = new object();
        private static StorageFolder _folder;
        private static Dictionary<string, long> _index; // icon key -> last-used ticks (LRU only, no TTL)
        private static bool _indexDirty;
        private const int IndexWriteEvery = 8;
        private static int _savesSinceIndexWrite;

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

        // ----- Catalog (single entry, no per-key indexing needed) -----

        public static byte[] TryLoadCatalogBytes()
        {
            try
            {
                var file = Folder.GetFileAsync(CatalogFileName).AsTask().Result;
                using (var stream = file.OpenReadAsync().AsTask().Result)
                using (var reader = new BinaryReader(stream.AsStreamForRead()))
                    return reader.ReadBytes((int)stream.Size);
            }
            catch
            {
                return null; // not cached yet, or unreadable - caller re-fetches
            }
        }

        public static void SaveCatalogBytes(byte[] frpcBytes)
        {
            try
            {
                var file = Folder.CreateFileAsync(CatalogFileName, CreationCollisionOption.ReplaceExisting).AsTask().Result;
                using (var stream = file.OpenAsync(FileAccessMode.ReadWrite).AsTask().Result)
                using (var writer = new BinaryWriter(stream.AsStreamForWrite()))
                {
                    writer.Write(frpcBytes);
                    writer.Flush();
                }
            }
            catch
            {
                // Best-effort - a failed write just means the catalog gets re-fetched next launch.
            }
        }

        // ----- Individual icon PNGs -----

        private static string IconKey(long iconId, double scale)
        {
            return iconId.ToString(CultureInfo.InvariantCulture) + "_" + Math.Round(scale * 10);
        }

        private static void EnsureIndexLoadedLocked()
        {
            if (_index != null) return;
            _index = new Dictionary<string, long>();

            var ticksByKey = new Dictionary<string, long>();
            try
            {
                var file = Folder.GetFileAsync(IndexFileName).AsTask().Result;
                string text = FileIO.ReadTextAsync(file).AsTask().Result;
                foreach (var line in text.Split('\n'))
                {
                    var parts = line.Trim().Split('\t');
                    long ticks;
                    if (parts.Length == 2 && long.TryParse(parts[1], out ticks))
                        ticksByKey[parts[0]] = ticks;
                }
            }
            catch
            {
                // No index yet, or unreadable - every key found below gets a fresh timestamp.
            }

            try
            {
                long now = DateTime.UtcNow.Ticks;
                foreach (var f in Folder.GetFilesAsync().AsTask().Result)
                {
                    if (f.Name == IndexFileName || f.Name == CatalogFileName) continue;
                    if (!f.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
                    string key = f.Name.Substring(0, f.Name.Length - ".png".Length);
                    long ticks;
                    _index[key] = ticksByKey.TryGetValue(key, out ticks) ? ticks : now;
                }
            }
            catch
            {
                // Enumeration failed - leave the index empty, every icon lookup misses and
                // re-fetches.
            }
        }

        private static void SaveIndexLocked()
        {
            if (!_indexDirty) return;
            try
            {
                var sb = new System.Text.StringBuilder();
                foreach (var kv in _index)
                    sb.Append(kv.Key).Append('\t').Append(kv.Value).Append('\n');
                var file = Folder.CreateFileAsync(IndexFileName, CreationCollisionOption.ReplaceExisting).AsTask().Result;
                FileIO.WriteTextAsync(file, sb.ToString()).AsTask().Wait();
                _indexDirty = false;
            }
            catch
            {
                // Best-effort - a stale/unwritten index just means slightly worse eviction
                // choices next launch.
            }
        }

        public static byte[] TryLoadIcon(long iconId, double scale)
        {
            string key = IconKey(iconId, scale);
            lock (_lock)
            {
                EnsureIndexLoadedLocked();
                if (!_index.ContainsKey(key)) return null;
            }

            try
            {
                var file = Folder.GetFileAsync(key + ".png").AsTask().Result;
                byte[] bytes;
                using (var stream = file.OpenReadAsync().AsTask().Result)
                using (var reader = new BinaryReader(stream.AsStreamForRead()))
                    bytes = reader.ReadBytes((int)stream.Size);

                lock (_lock)
                {
                    _index[key] = DateTime.UtcNow.Ticks;
                    _indexDirty = true;
                }
                return bytes;
            }
            catch
            {
                lock (_lock) { _index.Remove(key); }
                return null;
            }
        }

        public static void SaveIcon(long iconId, double scale, byte[] pngBytes)
        {
            string key = IconKey(iconId, scale);
            try
            {
                var file = Folder.CreateFileAsync(key + ".png", CreationCollisionOption.ReplaceExisting).AsTask().Result;
                using (var stream = file.OpenAsync(FileAccessMode.ReadWrite).AsTask().Result)
                using (var writer = new BinaryWriter(stream.AsStreamForWrite()))
                {
                    writer.Write(pngBytes);
                    writer.Flush();
                }

                lock (_lock)
                {
                    EnsureIndexLoadedLocked();
                    _index[key] = DateTime.UtcNow.Ticks;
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
                // Pure optimization - a failed write just means this icon re-fetches next time.
            }
        }

        private static void EvictIfNeededLocked()
        {
            if (_index.Count <= MaxIconEntries) return;
            var oldest = _index.OrderBy(kv => kv.Value)
                                .Take(_index.Count - MaxIconEntries)
                                .Select(kv => kv.Key)
                                .ToList();
            foreach (var key in oldest)
            {
                try
                {
                    var file = Folder.GetFileAsync(key + ".png").AsTask().Result;
                    file.DeleteAsync().AsTask().Wait();
                }
                catch
                {
                    // Already gone, or a transient I/O error - drop from the index either way.
                }
                _index.Remove(key);
            }
        }
    }
}
