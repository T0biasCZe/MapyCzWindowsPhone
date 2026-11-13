namespace MapyCzWpClientRT.Pages
{
    /// <summary>Frame.Navigate's parameter for PlacePage - PHONE-POI-PLAN "place page" follow-
    /// on. Deliberately just the two fields PlacePage actually uses today (Title in the
    /// PageHeaderBand, Id kept alongside it for whenever a real detail fetch is wired up) -
    /// grow this alongside PlacePage itself, not ahead of it. Built by MapView's
    /// OpenPlaceRequested subscription (see Core/Messages.cs) from the portable, platform-free
    /// fields that message already carries - PoiModule itself never references this type or
    /// any other Pages/Frame navigation type directly, per PHONE-APP-PLAN.md's "a module never
    /// touches a platform type directly".</summary>
    public sealed class PlaceNavigationArgs
    {
        public long PoiId;
        public string Title;

        /// <summary>PoiPlacement.Source ("base"/"firm"/...) - PlacePage needs this (alongside
        /// PoiId) to build the real detail/photos/reviews requests - see MapRender.Poi.
        /// PoiDetailProtocol.BuildDetailCall's own doc comment for why both are required.</summary>
        public string Source;

        /// <summary>Known immediately (no fetch needed) - see OpenPlaceRequested's own doc
        /// comment on why this is carried separately instead of waiting on PoiDetail.Lat/Lon.</summary>
        public double Lat;
        public double Lon;
    }
}
