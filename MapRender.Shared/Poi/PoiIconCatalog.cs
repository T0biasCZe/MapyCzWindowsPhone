using System;
using System.Collections.Generic;
using System.Globalization;
using MapRender.Frpc;

namespace MapRender.Poi {
    public sealed class PoiIconInfo {
        /// <summary>The numeric id actually used in the icon URL - NOT the same as any typeId.</summary>
        public long Id;
        public int Width;
        public int Height;
    }

    /// <summary>
    /// typeId -> icon URL lookup. A /poiagg "lookupbox" response never carries icon info itself;
    /// you have to fetch this separately (mapy.com's own client does this once at startup via
    /// SMap.POIServer.FRPC.prototype.getPOIParams -> FRPC method "poiicons", empty args, same
    /// endpoint). Response shape verified against a real capture:
    ///   { poiicon: [{id, width, height}, ...], poitype: [{id, icon_id}, ...], status, statusMessage }
    /// where poitype[].id == marker.TypeId, and poitype[].icon_id indexes into poiicon[].id, which
    /// is the number that goes in the URL - confirmed live: typeId 1415 (plesos) -> icon_id 68 ->
    /// https://api.mapy.com/poiimg/icon/68 serves a real PNG. Some typeIds (e.g. bare trail-line
    /// types) have no poitype entry at all - GetIconUrl returns null for those, on purpose.
    /// </summary>
    public sealed class PoiIconCatalog {
        public const string DefaultBaseUrl = "https://api.mapy.com/poiimg/icon";

        /// <summary>FRPC method name for the catalog call. Empty argument list.</summary>
        public const string FrpcMethod = "poiicons";

        private readonly Dictionary<long, long> _typeIdToIconId = new Dictionary<long, long>();
        private readonly Dictionary<long, PoiIconInfo> _iconsById = new Dictionary<long, PoiIconInfo>();

        /// <summary>Number of typeId -&gt; icon mappings. 0 means the catalog is unusable and every
        /// POI will fall back to no icon, so callers should treat it as a failed fetch.</summary>
        public int TypeCount { get { return _typeIdToIconId.Count; } }

        public int IconCount { get { return _iconsById.Count; } }

        /// <summary>The exact request bytes for the catalog call. Constant - build it once and
        /// let the platform host POST it, so nothing in MapRender.Shared needs an HTTP stack
        /// (WP8.1 and desktop have entirely different ones).</summary>
        public static byte[] BuildRequest() {
            return FrpcWriter.BuildCall(FrpcMethod, new List<object>());
        }

        /// <summary>Parses a raw "poiicons" FRPC response - live or replayed from disk cache.
        /// Throws FrpcParseException on anything that isn't a Response struct, so a truncated or
        /// error-page cache entry fails loudly instead of silently yielding an empty catalog.</summary>
        public static PoiIconCatalog Parse(byte[] frpcResponse) {
            if (frpcResponse == null) throw new ArgumentNullException(nameof(frpcResponse));
            FrpcMessage msg = FrpcReader.Decode(frpcResponse);
            if (msg.Type != FrpcMessageType.Response)
                throw new FrpcParseException("Expected an FRPC Response message, got " + msg.Type);
            var root = msg.Value as IDictionary<string, object>;
            if (root == null)
                throw new FrpcParseException("FRPC response value was not a struct (got " +
                    (msg.Value == null ? "null" : msg.Value.GetType().Name) + ")");
            return FromFrpc(root);
        }

        public bool TryGetIcon(long typeId, out PoiIconInfo icon) {
            long iconId;
            if (_typeIdToIconId.TryGetValue(typeId, out iconId) && _iconsById.TryGetValue(iconId, out icon))
                return true;
            icon = null;
            return false;
        }

        /// <summary>Icon image URL for a marker's typeId, or null if this type has no icon at all.</summary>
        public string GetIconUrl(long typeId, double scale = 2.0) {
            PoiIconInfo icon;
            if (!TryGetIcon(typeId, out icon)) return null;
            return IconUrl(icon.Id, scale);
        }

        /// <summary>Image URL for an icon id (poiicon[].id / poitype[].icon_id), independent of
        /// which typeIds point at it - many do, which is exactly why icons are worth caching.</summary>
        public static string IconUrl(long iconId, double scale) {
            return DefaultBaseUrl + "/" + iconId.ToString(CultureInfo.InvariantCulture) +
                   "?scale=" + scale.ToString(CultureInfo.InvariantCulture);
        }

        internal static PoiIconCatalog FromFrpc(IDictionary<string, object> root) {
            var catalog = new PoiIconCatalog();

            object iconsObj;
            if (root.TryGetValue("poiicon", out iconsObj)) {
                var list = iconsObj as List<object>;
                if (list != null) {
                    foreach (object item in list) {
                        var dict = item as IDictionary<string, object>;
                        if (dict == null) continue;
                        var info = new PoiIconInfo();
                        object v;
                        if (dict.TryGetValue("id", out v)) info.Id = Convert.ToInt64(v);
                        if (dict.TryGetValue("width", out v)) info.Width = Convert.ToInt32(v);
                        if (dict.TryGetValue("height", out v)) info.Height = Convert.ToInt32(v);
                        catalog._iconsById[info.Id] = info;
                    }
                }
            }

            object typesObj;
            if (root.TryGetValue("poitype", out typesObj)) {
                var list = typesObj as List<object>;
                if (list != null) {
                    foreach (object item in list) {
                        var dict = item as IDictionary<string, object>;
                        if (dict == null) continue;
                        object idVal, iconIdVal;
                        if (dict.TryGetValue("id", out idVal) && dict.TryGetValue("icon_id", out iconIdVal))
                            catalog._typeIdToIconId[Convert.ToInt64(idVal)] = Convert.ToInt64(iconIdVal);
                    }
                }
            }

            return catalog;
        }
    }
}
