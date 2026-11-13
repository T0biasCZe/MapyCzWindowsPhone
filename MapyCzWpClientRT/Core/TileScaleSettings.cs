using Windows.Storage;

namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// PHONE-TILE-SCALE-PLAN.md's "set once, forget" preference - the user picks it once on
    /// SettingsPage, then every future MapView/MapViewTransform reads it back on construction.
    /// Deliberately NOT a live IModuleBus message: SettingsPage and MapPage are separate Frame
    /// navigations, each tearing down/recreating their own module graph (a fresh ModuleBus
    /// every MapPage.xaml.cs load, see its Initialize) - there is no live bus connecting them
    /// to push a change across. Roaming/local app settings (ApplicationData.LocalSettings) is
    /// the right persistence layer for exactly this shape of preference; the next time MapPage
    /// is navigated to (immediately, since Settings is reached FROM the map and returned to)
    /// its brand new MapViewTransform just reads the latest saved value from here.
    /// </summary>
    public static class TileScaleSettings
    {
        private const string Key = "TileRenderScale";

        /// <summary>Matches MapViewTransform's own hardcoded default - the user's stated
        /// preference for the new default, see PHONE-TILE-SCALE-PLAN.md's intro.</summary>
        public const double DefaultScale = 1.5;

        public static double Load()
        {
            object stored;
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue(Key, out stored) && stored is double)
                return (double)stored;
            return DefaultScale;
        }

        /// <summary>Snaps to the nearest of the three real levels, same guard
        /// MapViewTransform.SetTileRenderScale uses - kept here too so a caller writing
        /// straight to storage (bypassing a live MapViewTransform, as SettingsPage does) can't
        /// persist an untested value either.</summary>
        public static void Save(double scale)
        {
            double[] allowed = { 1.0, 1.5, 2.0 };
            double best = allowed[0];
            double bestDelta = System.Math.Abs(scale - best);
            foreach (var a in allowed)
            {
                double delta = System.Math.Abs(scale - a);
                if (delta < bestDelta) { best = a; bestDelta = delta; }
            }
            ApplicationData.Current.LocalSettings.Values[Key] = best;
        }
    }
}
