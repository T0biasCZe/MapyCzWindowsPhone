using Windows.Storage;

namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// Same "set once, forget" shape as TileScaleSettings (see that file's doc comment for why
    /// ApplicationData.LocalSettings, not a live IModuleBus message: Settings and the map are
    /// separate Frame navigations with no live bus between them). Read by
    /// Modules/Hillshade/HillshadeModule.cs's own Initialize - see PHONE-HILLSHADE-PLAN.md's
    /// separate-overlay rewrite Stage 5 for why that moved off RendererModule.
    /// </summary>
    public static class HillshadeSettings
    {
        private const string Key = "HillshadeEnabled";

        /// <summary>On by default - it's the reason this feature exists, and the user should
        /// see it without an extra opt-in step. Toggle off in Settings if it turns out to cost
        /// too much on real hardware.</summary>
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
