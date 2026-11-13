using System.Collections.Generic;
using MapRender.Route;

namespace MapRender.Poi
{
    /// <summary>
    /// One POI ready to place: its global map pixel position at the current display zoom, plus
    /// the identity and description a tap needs to report. Lat/Lon are carried alongside the
    /// projected position because the projection is one-way in practice - recovering WGS84 from
    /// pixels means inverting the Mercator transform at the right zoom, and the marker already
    /// told us the answer.
    /// </summary>
    public sealed class PoiPlacement
    {
        public double GlobalX;
        public double GlobalY;
        public double Lat;
        public double Lon;
        public long TypeId;
        public long Id;
        public string Title;

        /// <summary>The id-namespace this POI's numeric Id lives in - "base" (a plain point POI)
        /// or "firm" (a business) in every sample captured so far, occasionally "osm". This is
        /// exactly the idType a PoiDetailProtocol.BuildDetailCall(source, id) needs - see that
        /// class's own doc comment and br4-research/poidata/POI-DETAIL-PROTOCOL.md for how this
        /// was reverse-engineered (verified byte-for-byte: a captured detail response's own "id"
        /// field matched the request's id param exactly, for both a "base" and a "firm" POI).</summary>
        public string Source;

        /// <summary>Non-null only for a POI whose "geom" is type "linestring" (e.g. Prague's
        /// metro-line overlay, source="base", title "Trasa metra A/B/C" - reverse-engineered from
        /// a real poiagg/lookupbox capture, br4-research/poiagg_prague_metro). One decoded WGS84
        /// vertex list per geometry part (MapyGeometryCodec.Decode of PoiGeometry.Data's raw
        /// strings) - almost always exactly one part for a line. Null for an ordinary point POI
        /// and, for now, for polygon/multipolygon geometries too (area-fill rendering is a
        /// separate, not-yet-built feature - see PoiModule's own parsing site).</summary>
        public List<List<GeoPoint>> LineParts;

        /// <summary>Draw style for LineParts, straight off the same POI's "geom.style" dict -
        /// null unless LineParts is.</summary>
        public PoiLineStyle? LineStyle;
    }

    /// <summary>A linestring POI's own draw style, as sent by mapy.cz itself (color/width/opacity
    /// plus an outline variant) - see PoiModule.ParseLineStyle for the lenient FRPC-value read
    /// (per [[frpc-field-types-must-be-checked]], never assume a numeric field's wire type).</summary>
    public struct PoiLineStyle
    {
        public string Color;
        public double Width;
        public double Opacity;
        public string OutlineColor;
        public double OutlineWidth;
        public double OutlineOpacity;
    }
}
