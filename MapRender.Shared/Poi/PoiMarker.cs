using System;
using System.Collections.Generic;

namespace MapRender.Poi {
    /// <summary>
    /// One POI entry's "geom" sub-struct. Present only on markers that carry an outline
    /// (lakes, caves-as-areas, trails, ...) - plain point POIs have no "geom" at all.
    /// </summary>
    public sealed class PoiGeometry {
        /// <summary>"polygon", "linestring" or "multipolygon" in every sample seen so far.</summary>
        public string Type;

        /// <summary>
        /// One raw encoded geometry string per part (multipolygon = several parts, one polygon/
        /// linestring is a single-item list). NOT decoded yet - this looks like a Google-style
        /// encoded polyline variant, distinct from FRPC itself. Left raw on purpose; decode it
        /// separately once you need actual coordinates.
        /// </summary>
        public List<string> Data = new List<string>();

        /// <summary>Draw style for this geometry (color/opacity/outlineOpacity/outlineWidth) - values
        /// arrive as FRPC strings (e.g. "1.0"), not numbers, so they're kept untyped here.</summary>
        public IDictionary<string, object> Style;

        /// <summary>Per-part style overrides for multipolygon geometries; empty in samples seen so far.</summary>
        public object Styles;

        internal static PoiGeometry FromFrpc(IDictionary<string, object> dict) {
            var geom = new PoiGeometry();

            object typeObj;
            if (dict.TryGetValue("type", out typeObj)) geom.Type = typeObj as string;

            object dataObj;
            if (dict.TryGetValue("data", out dataObj)) {
                var list = dataObj as List<object>;
                if (list != null) {
                    foreach (object item in list) {
                        string s = item as string;
                        if (s != null) geom.Data.Add(s);
                    }
                } else {
                    string single = dataObj as string;
                    if (single != null) geom.Data.Add(single);
                }
            }

            object styleObj;
            if (dict.TryGetValue("style", out styleObj)) geom.Style = styleObj as IDictionary<string, object>;

            object stylesObj;
            if (dict.TryGetValue("styles", out stylesObj)) geom.Styles = stylesObj;

            return geom;
        }
    }

    /// <summary>
    /// One decoded /poiagg marker. Field names/nesting below were verified by actually decoding
    /// a real captured response, not guessed from the minified JS - see PoiAggClient remarks.
    /// Every field mapy.com might still send but this class doesn't know about survives in
    /// <see cref="RawFields"/>, so nothing is silently dropped (e.g. if a future vector-map
    /// response variant adds text-label fields, they'll show up there even before this class
    /// is updated to expose them properly).
    /// </summary>
    public sealed class PoiMarker {
        public long Id;
        public long TypeId;
        public string Title;
        public string Source; // e.g. "osm"
        public double Lat;
        public double Lon;

        /// <summary>True when this marker's outline was included directly in the lookupbox response
        /// (as opposed to needing a follow-up detail/description call).</summary>
        public bool GeomInLookup;

        /// <summary>Null for plain point markers - most caves/towers/lookouts in the sample had no geom.</summary>
        public PoiGeometry Geometry;

        /// <summary>The full decoded struct for this POI, untouched - your escape hatch for any field
        /// not modeled above.</summary>
        public IDictionary<string, object> RawFields;

        internal static PoiMarker FromFrpc(IDictionary<string, object> dict) {
            var marker = new PoiMarker { RawFields = dict };

            object v;
            if (dict.TryGetValue("id", out v)) marker.Id = ToLong(v);
            if (dict.TryGetValue("typeId", out v)) marker.TypeId = ToLong(v);
            if (dict.TryGetValue("title", out v)) marker.Title = v as string;
            if (dict.TryGetValue("source", out v)) marker.Source = v as string;
            if (dict.TryGetValue("geomInLookup", out v) && v is bool) marker.GeomInLookup = (bool)v;

            object markObj;
            if (dict.TryGetValue("mark", out markObj)) {
                var markDict = markObj as IDictionary<string, object>;
                if (markDict != null) {
                    object lat, lon;
                    if (markDict.TryGetValue("lat", out lat)) marker.Lat = ToDouble(lat);
                    if (markDict.TryGetValue("lon", out lon)) marker.Lon = ToDouble(lon);
                }
            }

            object geomObj;
            if (dict.TryGetValue("geom", out geomObj)) {
                var geomDict = geomObj as IDictionary<string, object>;
                if (geomDict != null) marker.Geometry = PoiGeometry.FromFrpc(geomDict);
            }

            return marker;
        }

        private static long ToLong(object value) {
            return value == null ? 0 : Convert.ToInt64(value);
        }

        private static double ToDouble(object value) {
            return value == null ? 0.0 : Convert.ToDouble(value);
        }

        public override string ToString() {
            return string.Format("[{0}] {1} (typeId={2}, {3:F5},{4:F5}{5})",
                Id, Title, TypeId, Lat, Lon, Geometry != null ? ", geom=" + Geometry.Type : "");
        }
    }
}
