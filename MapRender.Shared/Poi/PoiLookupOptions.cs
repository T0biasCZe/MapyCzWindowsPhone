using System.Collections.Generic;

namespace MapRender.Poi {
    /// <summary>
    /// Extra knobs for a lookupbox call. Mirrors SMap.POIServer.FRPC.prototype._buildLookupArguments
    /// in mapy.com's own poi.js.
    /// </summary>
    public sealed class PoiLookupOptions {
        /// <summary>
        /// Offset applied to the display zoom before it goes in the request's "zoom" field.
        ///
        /// poi.js uses -2, and this defaulted to -2 to match - but poi.js's "zoom" is not this
        /// renderer's display zoom, and the mismatch is invisible: a wrong correction just makes
        /// the POI layer uniformly too sparse, never an error. Measured directly with
        /// `Br4Decoder.exe poiagg 18.0940104 49.8979794 17 1520 716`, asking the live server for
        /// one fixed bounding box at each correction:
        ///
        ///     correction  zoom field  markers inside the bbox
        ///        -3          14            2
        ///        -2          15           11
        ///        -1          16           13
        ///         0          17           34
        ///        +1          18           41
        ///
        /// 0 is the match: at that setting the response contains exactly the POIs mapy.cz draws
        /// on the same view ("Lekarna Haj ve Slezsku", "Tenis Haj ve Slezsku", "Pivnice Pod
        /// Hurkou"), while -2 returned about a third of them.
        /// </summary>
        public int ZoomCorrection = 0;

        /// <summary>
        /// Meters covered by one screen pixel at the query's zoom/latitude. If left null,
        /// PoiAggClient computes it from zoom+latitude using the standard Web Mercator ground
        /// resolution formula (same one TileMapControl already uses for tile math).
        /// </summary>
        public double? PixelSize;

        /// <summary>Language codes to request, in priority order. mapy.com's own client sends 3.</summary>
        public List<string> Languages = new List<string> { "cs", "sk", "en" };

        /// <summary>
        /// Numeric POI dataset id to query. Confirmed from a real capture of mapy.com/cs/turisticka
        /// (the hiking map): mapsetId 3 is the "turistika" (hiking) layer - that's the default here.
        /// mapsetId is a plain FRPC int on the wire, not a string as poi.js's variable naming might
        /// suggest. Mutually exclusive with <see cref="Types"/>; if both are set, MapsetId wins
        /// (matches poi.js: "if (types instanceof Array) conf.type = types; else conf.mapsetId = types;").
        /// Set to null to omit it entirely (e.g. to fall back on <see cref="Types"/> instead).
        /// </summary>
        public long? MapsetId = 3;

        /// <summary>Explicit list of numeric POI type IDs to query instead of a whole mapset.</summary>
        public List<long> Types;
    }
}
