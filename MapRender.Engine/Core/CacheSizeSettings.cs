using System.Threading.Tasks;
using Windows.Storage;
using MapyCzWpClientRT.Modules.Renderer;

namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// User-selectable multiplier for both on-disk tile caches (rendered tiles: 500 base,
    /// source .br4/terrain tiles: 1000 base). Cached in memory after first read: the caches consult it on every
    /// eviction check. Takes effect immediately for eviction (a lowered value trims on the next save).
    ///
    /// Where it is kept: when the caches live in the shared Documents\MapyCzCache folder (CacheRoot) it is the "cacheSizeMultiplier" key of its
    /// settings.ini, so every app using that cache sees the same limit; otherwise (and as the seed for the file) ApplicationData.LocalSettings.
    /// The value is only trusted (and cached) once the cache location is resolved: before that the local value is returned without caching, so
    /// a call on the UI thread never triggers the blocking location probe.
    /// </summary>
    public static class CacheSizeSettings
    {
        private const string Key = "CacheSizeMultiplier";
        private const string IniKey = "cacheSizeMultiplier";
        public static readonly int[] Allowed = { 1, 2, 4, 8 };
        private static int _cached;

        public static int Load()
        {
            int c = _cached;
            if (c > 0) return c;
            c = LoadLocal();
            bool resolved = CacheRoot.IsResolved;
            if (resolved && CacheRoot.IsShared)
            {
                string fromFile = null;
                try { fromFile = Task.Run(() => CacheRoot.ReadSetting(IniKey)).Result; } catch { }
                int parsed;
                if (fromFile != null && int.TryParse(fromFile, out parsed)) c = Normalize(parsed);
            }
            if (resolved) _cached = c;
            return c;
        }

        public static void Save(int multiplier)
        {
            multiplier = Normalize(multiplier);
            _cached = multiplier;
            try { ApplicationData.Current.LocalSettings.Values[Key] = multiplier; }
            catch { }
            if (CacheRoot.IsResolved && CacheRoot.IsShared)
                Task.Run(() => CacheRoot.WriteSetting(IniKey, multiplier.ToString()));
        }

        /// <summary>First launch with the shared cache: copy the old LocalSettings value into settings.ini when the file has none. Background thread.</summary>
        internal static void MigrateToShared()
        {
            if (!CacheRoot.IsShared) return;
            if (CacheRoot.ReadSetting(IniKey) == null)
            {
                object stored;
                if (ApplicationData.Current.LocalSettings.Values.TryGetValue(Key, out stored) && stored is int)
                    CacheRoot.WriteSetting(IniKey, Normalize((int)stored).ToString());
            }
            _cached = 0;    // read the shared value on the next Load
        }

        private static int LoadLocal()
        {
            int c = 4;
            try
            {
                object stored;
                if (ApplicationData.Current.LocalSettings.Values.TryGetValue(Key, out stored) && stored is int)
                    c = Normalize((int)stored);
            }
            catch { }
            return c;
        }

        private static int Normalize(int m)
        {
            foreach (int a in Allowed) if (a == m) return m;
            return 4;
        }
    }
}
