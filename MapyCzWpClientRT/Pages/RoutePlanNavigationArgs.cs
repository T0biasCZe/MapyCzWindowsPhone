namespace MapyCzWpClientRT.Pages
{
    /// <summary>Frame.Navigate's parameter for RoutePlanPage - PHONE-ROUTE-UI-PLAN.md screen 2.
    /// Built by PlacePage.RouteButton_Click from its own PlaceNavigationArgs - the DESTINATION
    /// only. The start point is the user's own choice made on RoutePlanPage itself (defaults to
    /// GPS), so it is deliberately not part of this type.
    ///
    /// DestId/DestSource mirror PlaceNavigationArgs.PoiId/Source (a POI reached from PlacePage
    /// always has both) - RoutePlanProtocol's request needs id+source alongside the coordinate
    /// for every waypoint, not just the coordinate.</summary>
    public sealed class RoutePlanNavigationArgs
    {
        public string DestName;
        public double DestLat;
        public double DestLon;
        public long DestId;
        public string DestSource;
    }
}
