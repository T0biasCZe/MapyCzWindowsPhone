using Windows.Storage;

namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// Persists WHERE the map was last looking (center lat/lon + zoom) so a fresh app launch
    /// reopens exactly where the user left off, instead of jumping back to a fixed spawn point.
    /// Same ApplicationData.LocalSettings layer (and same static-class shape) as this folder's
    /// other preferences - see TileScaleSettings' own doc comment for why that's the right
    /// persistence seam for state MapPage reads once on construction.
    ///
    /// Stored as lat/lon degrees rather than MapViewTransform's own normalized Mercator
    /// centerX/centerY: it survives any future change to the internal projection convention,
    /// it's directly readable when debugging, and it matches the shape of the fallback below
    /// (which came from a real mapy.cz URL's own ?x=lon&amp;y=lat&amp;z=zoom parameters).
    ///
    /// The camera is remembered too (SaveCamera/LoadCamera): whether the 3D view was on, its tilt, and the map's rotation - by the user's request, so
    /// the app reopens looking at the map exactly the way it was left.
    /// </summary>
    public static class ViewStateSettings
    {
        private const string LatKey = "ViewCenterLat";
        private const string LonKey = "ViewCenterLon";
        private const string ZoomKey = "ViewZoom";
        private const string Is3DKey = "View3D";
        private const string PitchKey = "ViewPitch";
        private const string RotationKey = "ViewRotation";

        public const double DefaultPitch = 50.0;

        /// <summary>Fallback for a first run (or any unreadable/partial saved state) - the
        /// user's chosen default view, given as a real mapy.cz URL:
        /// ?x=15.6225586&amp;y=49.8025412&amp;z=7 (x is longitude, y is latitude). A country-wide
        /// z7 overview rather than a street-level zoom, so a brand-new install opens somewhere
        /// recognizable instead of an arbitrary field.</summary>
        public const double DefaultLatitude = 49.8025412;
        public const double DefaultLongitude = 15.6225586;
        public const int DefaultZoom = 7;

        /// <summary>Reads the saved view, falling back to the Default* constants above if
        /// nothing was saved yet or if any single value is missing//the wrong type - all three
        /// are written together, so a partial read means the stored set is untrustworthy and
        /// the default is the safer answer than mixing a saved zoom with a default position.</summary>
        public static void Load(out double latitude, out double longitude, out int zoom)
        {
            latitude = DefaultLatitude;
            longitude = DefaultLongitude;
            zoom = DefaultZoom;

            var values = ApplicationData.Current.LocalSettings.Values;
            object storedLat, storedLon, storedZoom;
            if (!values.TryGetValue(LatKey, out storedLat) || !(storedLat is double)) return;
            if (!values.TryGetValue(LonKey, out storedLon) || !(storedLon is double)) return;
            if (!values.TryGetValue(ZoomKey, out storedZoom) || !(storedZoom is int)) return;

            latitude = (double)storedLat;
            longitude = (double)storedLon;
            zoom = (int)storedZoom;
        }

        /// <summary>Writes all three together (see Load's own note on why a partial set is
        /// treated as no set at all). Called from MapView on a debounce after panning/zooming
        /// settles, and again on app suspend - see MapView's own comments for why both.</summary>
        public static void Save(double latitude, double longitude, int zoom)
        {
            var values = ApplicationData.Current.LocalSettings.Values;
            values[LatKey] = latitude;
            values[LonKey] = longitude;
            values[ZoomKey] = zoom;
        }

        /// <summary>The 3D switch, the tilt (degrees below the horizon) and the map rotation (degrees clockwise) as last left; a flat, north-up view with the default
        /// tilt when nothing was saved.</summary>
        public static void LoadCamera(out bool is3D, out double pitch, out double rotation)
        {
            is3D = false;
            pitch = DefaultPitch;
            rotation = 0;
            var values = ApplicationData.Current.LocalSettings.Values;
            object v;
            if (values.TryGetValue(Is3DKey, out v) && v is bool) is3D = (bool)v;
            if (values.TryGetValue(PitchKey, out v) && v is double) pitch = (double)v;
            if (values.TryGetValue(RotationKey, out v) && v is double) rotation = (double)v;
        }

        public static void SaveCamera(bool is3D, double pitch, double rotation)
        {
            var values = ApplicationData.Current.LocalSettings.Values;
            values[Is3DKey] = is3D;
            values[PitchKey] = pitch;
            values[RotationKey] = rotation;
        }
    }
}
