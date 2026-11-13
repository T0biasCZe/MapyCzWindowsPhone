namespace MapyCzWpClientRT.Platform
{
    /// <summary>Process-wide mirror of the latest GpsFixChanged, so a plain Page (RoutePlanPage's
    /// "Moje poloha" default) can read "where is the user right now" WITHOUT needing a reference
    /// to MapPage's own ModuleBus/GpsMarkerModule instance - those live only while MapPage's Frame
    /// entry exists, and RoutePlanPage is a separate page with none of that wiring available to
    /// it. GpsMarkerModule writes this alongside every Bus publish (see its PublishFix); nothing
    /// else writes it. A plain static, not a service resolved through IModuleContext, because it
    /// needs to be readable from code that HAS no IModuleContext at all.</summary>
    public static class LastKnownGps
    {
        public static bool HasFix;
        public static double Latitude;
        public static double Longitude;
        public static double AccuracyMeters;

        public static void Update(bool hasFix, double latitude, double longitude, double accuracyMeters)
        {
            HasFix = hasFix;
            Latitude = latitude;
            Longitude = longitude;
            AccuracyMeters = accuracyMeters;
        }
    }
}
