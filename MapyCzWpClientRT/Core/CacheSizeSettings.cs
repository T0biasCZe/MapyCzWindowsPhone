using Windows.Storage;

namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// User-selectable multiplier for both on-disk tile caches (rendered tiles: 500 base,
    /// source .br4/terrain tiles: 1000 base). Same set-once LocalSettings shape as
    /// TileScaleSettings. Cached in memory after first read: the caches consult it on every
    /// eviction check. Takes effect immediately for eviction (a lowered value trims on the next save).
    /// </summary>
    public static class CacheSizeSettings
    {
        private const string Key = "CacheSizeMultiplier";
        public static readonly int[] Allowed = { 1, 2, 4, 8 };
        private static int _cached;

        public static int Load()
        {
            int c = _cached;
            if (c > 0) return c;
            c = 1;
            try
            {
                object stored;
                if (ApplicationData.Current.LocalSettings.Values.TryGetValue(Key, out stored) && stored is int)
                    c = Normalize((int)stored);
            }
            catch { }
            _cached = c;
            return c;
        }

        public static void Save(int multiplier)
        {
            multiplier = Normalize(multiplier);
            _cached = multiplier;
            try { ApplicationData.Current.LocalSettings.Values[Key] = multiplier; }
            catch { }
        }

        private static int Normalize(int m)
        {
            foreach (int a in Allowed) if (a == m) return m;
            return 1;
        }
    }
}
