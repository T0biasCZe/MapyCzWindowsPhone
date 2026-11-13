namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// PHONE-POI-PLAN Stage 4 / PHONE-APP-PLAN.md's own "Tap dispatch" design (already speced
    /// there, built here for the first time) - a module that wants first crack at a tap on the
    /// map surface itself, as opposed to chrome (which uses ordinary XAML Tapped handlers
    /// directly, since chrome elements aren't part of the rotating/panning map content).
    /// MapView walks every registered target by descending TapPriority; the first one whose
    /// TryHandleTap returns true wins and stops the walk. No target returning true raises a
    /// background-tap message on the bus instead (a future module's concern, not built yet).
    /// </summary>
    public interface IMapTapTarget
    {
        /// <summary>Higher runs first. Suggested values from PHONE-APP-PLAN.md's own table:
        /// Interaction popups 100, Markers/search pins 60, PoiIcons 50, MapOverlay routes 40,
        /// base map 0.</summary>
        int TapPriority { get; }

        /// <summary>Returns true if this module handled the tap (consuming it - no lower-priority
        /// target sees it). Return false to let the next target try.</summary>
        bool TryHandleTap(MapTapContext context);
    }

    /// <summary>Everything a tap target needs to decide whether/how to react - built fresh by
    /// MapView for every single tap, never persisted. This is deliberate: a target's own hit
    /// data (e.g. PoiModule's accepted-icon positions) must be stored in MAP space and converted
    /// to screen space only here, at tap time - storing screen-space positions across frames
    /// would go stale the instant the view pans/rotates/zooms (HANDOFF invariant #4 from
    /// RENDERER-PLAN.md's POI section, carried forward to this port).</summary>
    public struct MapTapContext
    {
        /// <summary>Tap position in the same raw-device-pixel space MapView's own _transform and
        /// every band visual already use (DIP tap coordinates pre-multiplied by the view's
        /// display scale) - NOT DIPs.</summary>
        public double ScreenX;
        public double ScreenY;

        public MapViewState View;

        /// <summary>Touch hit-box widening, computed from DisplayInformation.LogicalDpi by the
        /// caller (MapView) targeting ~9mm - never hardcoded, per PHONE-APP-PLAN.md's own "Tap
        /// dispatch" section.</summary>
        public double SlopPixels;
    }
}
