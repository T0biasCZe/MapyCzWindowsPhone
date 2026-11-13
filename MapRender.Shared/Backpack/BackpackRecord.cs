namespace MapRender.Backpack
{
    /// <summary>One saved place in Baťůžek. See br4-research (Baťůžek plan, 2026-09-13) for the
    /// feature this backs.
    ///
    /// NO separate Home/Work "kind" or slot - the user's own correction (2026-09-13): the old
    /// mapy.cz app didn't have one either. "Domov"/"Práce" in the reference screenshot are just
    /// ordinary favourites whose TITLE was renamed to that custom text via the pencil icon - see
    /// Title's own doc comment. Every record here is the same kind of thing.
    ///
    /// Portable data only - no Windows.Storage here, so this (and BackpackCodec) can be exercised
    /// from Br4Decoder same as GeoPoint/RoutePlan. Identity is (Source, PoiId) - the same pair
    /// PoiDetailProtocol.BuildDetailCall needs, so a saved record can always re-open its real
    /// PlacePage.</summary>
    public sealed class BackpackRecord
    {
        /// <summary>PoiPlacement.Source ("base"/"firm"/"addr"/"pubt"/...).</summary>
        public string Source;

        public long PoiId;

        /// <summary>The place's own name by default, but freely RENAMEABLE - the pencil icon on
        /// BackpackPage overwrites this with custom text ("Domov", "Práce", or anything else),
        /// same mechanism the old mapy.cz app used. Subtitle (the real address/description) is
        /// left untouched by a rename, so the place's own context stays visible underneath the
        /// custom name.</summary>
        public string Title;

        /// <summary>Address/description line shown under the title - PoiDetail.AddressText when
        /// starring from PlacePage, "" if unavailable. NOT touched by renaming Title.</summary>
        public string Subtitle;

        public double Lat;
        public double Lon;
    }
}
