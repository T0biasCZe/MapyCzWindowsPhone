using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using Windows.Storage;
using MapyCzWpSqliteSpike;
using MapyCzWpClientRT.Terrain3D;

namespace MapyCzWpClientRT.Modules.Renderer
{
    /// <summary>
    /// One-off, resumable import of the OLD file-per-tile caches into the SQLite databases (<see cref="TileDb"/>): the private ones in LocalFolder
    /// (TileCache, SourceTileCache, PoiCache, PoiIconCache) and the interim shared layout in Documents\MapyCzCache (RenderedTiles\v6, SourceTiles, PoiGrid,
    /// PoiIcons). Every file is read, stored as a row and deleted; what is left (a crash, a failure) is picked up by the next launch. Runs on a
    /// low-priority thread a while after launch, and only after the databases are open - listing a big Documents folder occupies the WinRT broker for ~30 s,
    /// which would otherwise delay opening them.
    ///
    /// Rows keep their age: the old index files (_index.tsv) give the "last used" order (rendered) and the fetched-at time (source), files are imported
    /// oldest first so the databases' LRU order matches. When there are more files than the cache cap only the newest ones are imported. POI grid blocks
    /// are not imported (a week-TTL cache, refetched on demand), just deleted. A file read from the Documents library costs ~40-60 ms, so a full cache
    /// takes minutes - hence background and resumable.
    /// </summary>
    internal static class CacheMigration
    {
        private sealed class Job
        {
            public string Name;
            public StoreKind Store;
            public int Group;
            public string KeyPrefix;
            public string Ext;
            public Func<int> Cap;               // null: import everything
            public bool Import = true;          // false: just delete the files
            public bool UseIndexAsFetched;      // source tiles: the index's tick column is the fetched-at time
            public string LocalFolder;          // name in LocalFolder, or null
            public string[] SharedPath;         // path below the shared Documents root, or null
        }

        private const string DoneKey = "CacheDbMigrationDone";
        private static int _started;

        public static void StartInBackground()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0) return;
            try { if (ApplicationData.Current.LocalSettings.Values.ContainsKey(DoneKey)) return; } catch (Exception) { }
            LowPriorityWork.Run(() =>
            {
                try
                {
                    System.Threading.Tasks.Task.Delay(10000).Wait();     // let the first map frame load before competing for the flash
                    Run();
                }
                catch (Exception ex) { Terrain3DLog.Write("cache migration crashed: " + ex.GetType().Name + ": " + ex.Message); }
            });
        }

        private static void Run()
        {
            // Old settings value -> settings.ini (only when the file has none yet).
            try { if (CacheRoot.IsShared) Core.CacheSizeSettings.MigrateToShared(); } catch (Exception) { }

            // The databases first (see the class comment). If one cannot be opened (another app has it) try again next launch.
            foreach (StoreKind k in new[] { StoreKind.Rendered, StoreKind.Source, StoreKind.Small })
                if (TileDb.Get(k) == null) { Terrain3DLog.Write("cache migration: database " + k + " not available, postponed"); return; }

            var jobs = new List<Job>
            {
                new Job { Name = "rendered", Store = StoreKind.Rendered, Group = 0, KeyPrefix = "", Ext = ".tile", Cap = () => 500 * Core.CacheSizeSettings.Load(),
                          LocalFolder = "TileCache", SharedPath = new[] { "RenderedTiles", DiskTileCache.VersionFolder } },
                new Job { Name = "source", Store = StoreKind.Source, Group = 0, KeyPrefix = "", Ext = null, Cap = () => 1000 * Core.CacheSizeSettings.Load(), UseIndexAsFetched = true,
                          LocalFolder = "SourceTileCache", SharedPath = new[] { "SourceTiles" } },
                new Job { Name = "poi grid", Store = StoreKind.Small, Group = 0, KeyPrefix = "g:", Ext = ".poi", Import = false,
                          LocalFolder = "PoiCache", SharedPath = new[] { "PoiGrid" } },
                new Job { Name = "poi icons", Store = StoreKind.Small, Group = 1, KeyPrefix = "i:", Ext = null, Cap = () => 200,
                          LocalFolder = "PoiIconCache", SharedPath = new[] { "PoiIcons" } },
            };

            bool allClean = true;
            foreach (Job job in jobs)
            {
                foreach (StorageFolder dir in FindOldFolders(job))
                {
                    try { if (!Migrate(job, dir)) allClean = false; }
                    catch (Exception ex) { allClean = false; Terrain3DLog.Write("cache migration of " + job.Name + " failed: " + ex.GetType().Name + ": " + ex.Message); }
                }
            }
            TileDb.FlushAll();
            if (allClean)
            {
                // The empty parent folders of the old shared layout.
                if (CacheRoot.IsShared)
                    foreach (string parent in new[] { "RenderedTiles", "SourceTiles", "PoiGrid", "PoiIcons" })
                    {
                        try
                        {
                            StorageFolder p = CacheRoot.Root.GetFolderAsync(parent).AsTask().Result;
                            if (p.GetItemsAsync().AsTask().Result.Count == 0) p.DeleteAsync().AsTask().Wait();
                        }
                        catch (Exception) { }
                    }
                try { ApplicationData.Current.LocalSettings.Values[DoneKey] = 1; } catch (Exception) { }
                Terrain3DLog.Write("cache migration: finished, nothing left to import");
            }
        }

        private static IEnumerable<StorageFolder> FindOldFolders(Job job)
        {
            var found = new List<StorageFolder>();
            try
            {
                StorageFolder local = ApplicationData.Current.LocalFolder.GetFolderAsync(job.LocalFolder).AsTask().Result;
                found.Add(local);
            }
            catch (Exception) { }
            if (CacheRoot.IsShared)
            {
                try
                {
                    StorageFolder f = CacheRoot.Root;
                    foreach (string part in job.SharedPath) f = f.GetFolderAsync(part).AsTask().Result;
                    found.Add(f);
                }
                catch (Exception) { }
            }
            return found;
        }

        /// <summary>Imports one old folder. True when it is gone afterwards.</summary>
        private static bool Migrate(Job job, StorageFolder dir)
        {
            var sw = Stopwatch.StartNew();
            Dictionary<string, long> ticks = ReadIndex(dir);
            IReadOnlyList<StorageFile> all = dir.GetFilesAsync().AsTask().Result;
            long listMs = sw.ElapsedMilliseconds;

            var items = new List<KeyValuePair<string, StorageFile>>();     // key (no prefix), file
            foreach (StorageFile f in all)
            {
                string name = f.Name;
                if (name == "_index.tsv") continue;
                if (name == "catalog.frpc") { ImportCatalog(f); continue; }
                string ext = job.Ext;
                if (ext == null)
                {
                    int dot = name.LastIndexOf('.');
                    ext = dot > 0 ? name.Substring(dot) : "";
                }
                if (!name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) continue;
                items.Add(new KeyValuePair<string, StorageFile>(name.Substring(0, name.Length - ext.Length), f));
            }

            Func<string, long> tick = k => { long t; return ticks.TryGetValue(k, out t) ? t : 0; };
            List<KeyValuePair<string, StorageFile>> ordered = items.OrderBy(i => tick(i.Key)).ToList();       // oldest first
            int cap = job.Cap == null ? int.MaxValue : job.Cap();
            int skip = job.Import ? Math.Max(0, ordered.Count - cap) : ordered.Count;                           // the oldest beyond the cap are not worth importing

            TileStore store = TileDb.Get(job.Store);
            int imported = 0, dropped = 0, failed = 0;
            long now = DateTime.UtcNow.Ticks;
            for (int i = 0; i < ordered.Count; i++)
            {
                StorageFile f = ordered[i].Value;
                try
                {
                    if (i >= skip && store != null)
                    {
                        var buffer = FileIO.ReadBufferAsync(f).AsTask().Result;
                        byte[] bytes = buffer.Length == 0 ? null : buffer.ToArray();     // ToArray throws on an empty buffer; an empty file is junk
                        long fetched = job.UseIndexAsFetched && tick(ordered[i].Key) > 0 ? tick(ordered[i].Key) : now;
                        if (bytes != null) { store.Put(job.KeyPrefix + ordered[i].Key, job.Group, fetched, bytes, 0); imported++; }   // no per-put trimming: capped by the skip above
                        else dropped++;
                    }
                    else dropped++;
                    f.DeleteAsync().AsTask().Wait();
                }
                catch (Exception ex)
                {
                    if (failed++ == 0) Terrain3DLog.Write("cache migration " + job.Name + ": first failure on " + f.Name + ": " + Describe(ex));
                }
                if ((i & 63) == 63) { store = TileDb.Get(job.Store); }       // follows a close/reopen (suspend) while this runs
            }

            bool clean = false;
            if (failed == 0)
            {
                // What the loop did not touch (_index.tsv, files of another type) is worthless now and would keep the folder from being deleted.
                var handled = new HashSet<string>(ordered.Select(o => o.Value.Name));
                foreach (StorageFile f in all)
                {
                    if (handled.Contains(f.Name)) continue;
                    try { f.DeleteAsync().AsTask().Wait(); } catch (Exception) { }
                }
                try { dir.DeleteAsync().AsTask().Wait(); clean = true; }
                catch (Exception ex)
                {
                    // The Documents library may refuse to delete a folder. An empty folder left behind is harmless: do not retry forever because of it.
                    Terrain3DLog.Write("cache migration " + job.Name + ": cannot delete folder " + dir.Name + ": " + Describe(ex));
                    try { clean = dir.GetItemsAsync().AsTask().Result.Count == 0; } catch (Exception) { }
                }
            }
            Terrain3DLog.Write("cache migration " + job.Name + " from " + dir.Path + ": " + ordered.Count + " files (listed in " + listMs + " ms), imported " + imported +
                               ", dropped " + dropped + ", failed " + failed + ", " + sw.ElapsedMilliseconds + " ms total" + (clean ? "" : " - folder kept, retried next launch"));
            return clean;
        }

        private static string Describe(Exception ex)
        {
            var agg = ex as AggregateException;
            if (agg != null && agg.InnerException != null) ex = agg.InnerException;
            return ex.GetType().Name + ": " + ex.Message;
        }

        private static void ImportCatalog(StorageFile f)
        {
            try
            {
                var buffer = FileIO.ReadBufferAsync(f).AsTask().Result;
                byte[] bytes = buffer.Length == 0 ? null : buffer.ToArray();
                TileStore store = TileDb.Get(StoreKind.Small);
                if (bytes != null && store != null && store.Get("c:catalog", 0, false) == null) store.Put("c:catalog", 2, DateTime.UtcNow.Ticks, bytes, 0);
                f.DeleteAsync().AsTask().Wait();
            }
            catch (Exception) { }
        }

        /// <summary>key -> tick column of the old _index.tsv (last-used for rendered tiles, fetched-at for source tiles); empty when there is none.</summary>
        private static Dictionary<string, long> ReadIndex(StorageFolder dir)
        {
            var map = new Dictionary<string, long>();
            try
            {
                StorageFile file = dir.GetFileAsync("_index.tsv").AsTask().Result;
                foreach (string line in FileIO.ReadTextAsync(file).AsTask().Result.Split('\n'))
                {
                    string[] parts = line.Trim().Split('\t');
                    long t;
                    if (parts.Length >= 2 && long.TryParse(parts[1], out t)) map[parts[0]] = t;
                }
            }
            catch (Exception) { }
            return map;
        }
    }
}
