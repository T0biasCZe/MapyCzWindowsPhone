using System;
using MapyCzWpClientRT.Core;

namespace MapyCzWpClientRT.Map
{
    /// <summary>
    /// The map-space maths every overlay module needs to place something at a real-world
    /// position: global-map-pixel size for a view, lat/lon -&gt; those pixels, those pixels -&gt;
    /// rotated screen coordinates, and the metres-per-pixel scale that makes a real-world
    /// distance (a GPS accuracy radius) drawable.
    ///
    /// Extracted from PoiModule, which had MapToScreen as a private static - LabelModule's point
    /// labels already used the same RotateAroundViewportCenter formula independently, and
    /// GpsMarkerModule made it a third caller, which is where copy-pasting stops being the
    /// cheaper option. PoiModule now calls through here; nothing about the maths changed.
    ///
    /// EVERY coordinate here is in PHYSICAL pixels, not view pixels - MapView.
    /// UpdateViewportMetrics feeds the transform ActualWidth * _displayScale, and BandRoot is
    /// scaled back down by 1/_displayScale, so a module positioning its children in this space
    /// is already working in the units MapViewState reports.
    /// </summary>
    public static class MapProjection
    {
        /// <summary>WGS84 equatorial circumference in metres - the standard Web Mercator
        /// constant, used only by MetersPerPixel below.</summary>
        private const double EarthCircumferenceMeters = 40075016.686;

        /// <summary>Width (and height) of the whole world in map pixels at this view's zoom,
        /// INCLUDING the user's tile-render-scale setting (PHONE-TILE-SCALE-PLAN.md) - a 1.5x
        /// scale renders 1.5x more pixels per tile, so every map-pixel coordinate derived from
        /// it grows to match. Guards a zero/unset scale to 1.0 rather than collapsing the whole
        /// map to a point.</summary>
        public static double MapSize(MapViewState view)
        {
            double tileSize = MapViewTransform.TileSize * (view.TileRenderScale > 0 ? view.TileRenderScale : 1.0);
            return tileSize * Math.Pow(2, view.Zoom);
        }

        /// <summary>Real-world degrees -&gt; global map pixels for this view - the same Web
        /// Mercator projection MapViewTransform.CenterOnGps uses for the view centre, just
        /// scaled out to absolute pixels instead of normalized 0..1 units.</summary>
        public static void LatLonToMapPixels(MapViewState view, double latitude, double longitude,
                                             out double mapX, out double mapY)
        {
            double mapSize = MapSize(view);
            double normX = (longitude + 180.0) / 360.0;
            double sinLat = Math.Sin(latitude * Math.PI / 180.0);
            double normY = 0.5 - Math.Log((1.0 + sinLat) / (1.0 - sinLat)) / (4.0 * Math.PI);
            mapX = normX * mapSize;
            mapY = normY * mapSize;
        }

        /// <summary>Global map pixels -&gt; on-screen position, accounting for map rotation:
        /// RotateAroundViewportCenter(P, theta) = C + R(theta)(P - C). Callers that draw an
        /// UPRIGHT element (POI icons, point labels) apply this every OnViewChanged and move the
        /// element without ever rotating it; that's what keeps icons readable through a rotation
        /// gesture while still tracking their real map position.</summary>
        public static void MapToScreen(MapViewState view, double mapX, double mapY,
                                       out double screenX, out double screenY)
        {
            double mapSize = MapSize(view);
            double centerPx = view.CenterX * mapSize;
            double centerPy = view.CenterY * mapSize;
            double startX = Math.Round(centerPx - view.ViewportWidth / 2);
            double startY = Math.Round(centerPy - view.ViewportHeight / 2);
            double viewCenterX = view.ViewportWidth / 2.0;
            double viewCenterY = view.ViewportHeight / 2.0;
            double rad = view.RotationDegrees * Math.PI / 180.0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);

            double unrotatedX = mapX - startX;
            double unrotatedY = mapY - startY;
            double dx = unrotatedX - viewCenterX, dy = unrotatedY - viewCenterY;
            screenX = viewCenterX + dx * cos - dy * sin;
            screenY = viewCenterY + dx * sin + dy * cos;
        }

        /// <summary>Ground metres per map pixel at a given latitude - what turns a GPS accuracy
        /// radius in metres into a drawable pixel radius. Mercator stretches with latitude, so
        /// this is latitude-dependent by nature (the cos term); derived from the SAME MapSize
        /// above as MapToScreen, so a circle sized with it can never disagree with the dot
        /// positioned by it at any zoom or tile-render-scale.</summary>
        public static double MetersPerPixel(MapViewState view, double latitude)
        {
            return EarthCircumferenceMeters * Math.Cos(latitude * Math.PI / 180.0) / MapSize(view);
        }

        /// <summary>Great-circle distance in km between two WGS84 points (standard haversine,
        /// mean Earth radius). Added for the search results drawer's "distance from me" column
        /// - see PHONE-SEARCH-UI-PLAN.md's "distance" section for why the response's own
        /// simplifiedDistance field (distance from the search viewport's CENTER, not the user)
        /// isn't what gets shown there when a real GPS fix is available.</summary>
        public static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
        {
            const double earthRadiusKm = 6371.0;
            double dLat = (lat2 - lat1) * Math.PI / 180.0;
            double dLon = (lon2 - lon1) * Math.PI / 180.0;
            double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                       Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
                       Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            double c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
            return earthRadiusKm * c;
        }
    }
}
