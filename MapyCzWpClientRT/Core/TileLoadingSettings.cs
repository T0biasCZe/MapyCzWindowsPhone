using Windows.Storage;

namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// How the map tiles of the 3D map are loaded (Settings): whether a coarse tile is drawn first so a new view is covered quickly, and whether a
    /// half-done tile the view has moved far away from is given up. Read every frame / every tile (cached here), so a change applies at once.
    /// </summary>
    public static class TileLoadingSettings
    {
        private const string CoarseKey = "TilesCoarseFirst", AbortKey = "TilesAbortFar";
        private static bool? _coarseFirst, _abortFar;

        /// <summary>For a view that wants fine tiles (zoom 15 and more), the zoom-13 tile under it is rendered first: one of them covers 4x4 zoom-15
        /// tiles, so the view is filled (blurred) after a single render instead of after all the fine ones. On by default.</summary>
        public static bool CoarseFirst
        {
            get { if (!_coarseFirst.HasValue) _coarseFirst = Read(CoarseKey, true); return _coarseFirst.Value; }
            set { _coarseFirst = value; ApplicationData.Current.LocalSettings.Values[CoarseKey] = value; }
        }

        /// <summary>A tile being rendered is given up when the view has moved far from it (no longer wanted for a few seconds and well away from the
        /// view) and less than half of it is done - the threads then go to the new view. Off by default (advanced).</summary>
        public static bool AbortFar
        {
            get { if (!_abortFar.HasValue) _abortFar = Read(AbortKey, false); return _abortFar.Value; }
            set { _abortFar = value; ApplicationData.Current.LocalSettings.Values[AbortKey] = value; }
        }

        private static bool Read(string key, bool fallback)
        {
            try
            {
                object stored;
                if (ApplicationData.Current.LocalSettings.Values.TryGetValue(key, out stored) && stored is bool) return (bool)stored;
            }
            catch { }
            return fallback;
        }
    }
}
