using Windows.Storage;

namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// Turns GpsSmoothingModule's prediction on and off - PHONE-GPS-SMOOTHING-PLAN.md.
    ///
    /// Added as a DIAGNOSTIC (2026-09-14): on a bus the marker interpolates well but jumps
    /// sideways for about a second every few seconds before correcting. That is either the
    /// predictor reacting to a bad velocity estimate, or the GPS itself throwing out an
    /// occasional wild fix - and those look identical from the outside. With smoothing off the
    /// marker shows raw fixes and nothing else, so if it still jumps, the code is exonerated.
    /// Useful on its own merits afterwards, whichever way that lands.
    ///
    /// UNLIKE HillshadeSettings/TileScaleSettings/StopMapSettings, this is NOT set-once-forget:
    /// GpsSmoothingModule re-reads it on every fix, so flipping it takes effect as soon as the
    /// map is back on screen. That matters here specifically because MapPage is
    /// NavigationCacheMode="Required" - the module is never re-initialized on returning from
    /// Settings, so a load-at-Initialize setting would need a full app restart to switch, which
    /// is useless for comparing the two behaviours on a moving bus. The read is an in-memory
    /// dictionary lookup, so twice a second costs nothing.
    /// </summary>
    public static class GpsSmoothingSettings
    {
        private const string Key = "GpsSmoothingEnabled";

        /// <summary>On by default - smoothing is the intended behaviour; this switch exists to
        /// turn it OFF for comparison, not to opt into it.</summary>
        public const bool DefaultEnabled = true;

        public static bool Load()
        {
            object stored;
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue(Key, out stored) && stored is bool)
                return (bool)stored;
            return DefaultEnabled;
        }

        public static void Save(bool enabled)
        {
            ApplicationData.Current.LocalSettings.Values[Key] = enabled;
        }
    }
}
