using Windows.Storage;

namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// Same "set once, forget" shape as HillshadeSettings/TileScaleSettings (see either's doc
    /// comment for why ApplicationData.LocalSettings, not a live IModuleBus message). Read by
    /// StopMapPage's own OnNavigatedTo to decide whether to register a LabelModule alongside
    /// StopSignsModule - see TRANSIT-UI-PLAN.md's "Setting: street labels on the stop map"
    /// section for the real cost this trades off (LabelModule is one of the two background
    /// native-interop workers MapView.TryNavigate has to wait out before it can navigate away).
    /// </summary>
    public static class StopMapSettings
    {
        private const string Key = "StopMapLabelsEnabled";

        /// <summary>Off by default - unlike HillshadeSettings' DefaultEnabled=true, street
        /// labels cost real navigation latency on this specific page (see class doc comment)
        /// for a station view that's readable without them (the signs' own designation badges
        /// already orient the user), so this is an opt-in, not an opt-out.</summary>
        public const bool DefaultEnabled = false;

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
