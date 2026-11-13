using System;
using System.Collections.Generic;
using MapRender.Frpc;

namespace MapRender.Poi {
    /// <summary>
    /// The wire half of mapy.com's /poiagg endpoint - building a "lookupbox" call and parsing its
    /// answer - with no HTTP stack of its own, so WP8.1 and desktop can each bring their own.
    /// Extracted from ParserTest's PoiAggClient, which keeps the desktop HttpClient wrapper.
    ///
    /// This is the POI source the map itself uses. The poi/online/v7 .br4 tiles decode fine (see
    /// PoiTileReader, kept for Br4Decoder's poitest) but this repo only has a partial capture of
    /// them, with whole zoom levels missing; lookupbox answers for an arbitrary bounding box at
    /// an arbitrary zoom, so it covers every zoom without substituting a neighbouring data grid.
    /// </summary>
    public static class PoiAggProtocol {
        public const string DefaultEndpoint = "https://mapy.com/api/poiagg";
        public const string FrpcMethod = "lookupbox";
        public const string ContentType = "application/x-frpc";

        /// <summary>
        /// Builds the request bytes. Argument shape mirrors
        /// SMap.POIServer.FRPC.prototype._buildLookupArguments: four bbox doubles then a config
        /// struct of {zoom, pixelSize, lang, mapsetId|type}.
        /// </summary>
        public static byte[] BuildLookupBox(BoundingBox box, double displayZoom, PoiLookupOptions options) {
            options = options ?? new PoiLookupOptions();

            var conf = new Dictionary<string, object>();
            conf["zoom"] = (long)((int)Math.Round(displayZoom) + options.ZoomCorrection);
            conf["pixelSize"] = options.PixelSize ?? PixelSizeMeters(box.CenterLat, displayZoom);
            conf["lang"] = options.Languages;

            if (options.MapsetId.HasValue)
                conf["mapsetId"] = options.MapsetId.Value;
            else if (options.Types != null && options.Types.Count > 0)
                conf["type"] = options.Types;

            var parameters = new List<object> { box.MinLon, box.MinLat, box.MaxLon, box.MaxLat, conf };
            return FrpcWriter.BuildCall(FrpcMethod, parameters);
        }

        /// <summary>Parses a lookupbox response - live or replayed from a disk cache.</summary>
        public static PoiLookupResult ParseLookupResponse(byte[] data) {
            if (data == null) throw new ArgumentNullException(nameof(data));
            FrpcMessage msg = FrpcReader.Decode(data);
            if (msg.Type != FrpcMessageType.Response)
                throw new FrpcParseException("Expected an FRPC Response message, got " + msg.Type);

            var root = msg.Value as IDictionary<string, object>;
            if (root == null)
                throw new FrpcParseException("FRPC response value was not a struct (got " +
                    (msg.Value == null ? "null" : msg.Value.GetType().Name) + ")");

            var result = new PoiLookupResult { RawFields = root };

            object statusObj;
            if (root.TryGetValue("status", out statusObj)) result.Status = Convert.ToInt64(statusObj);
            object statusMsgObj;
            if (root.TryGetValue("statusMessage", out statusMsgObj)) result.StatusMessage = statusMsgObj as string;

            object poiObj;
            if (root.TryGetValue("poi", out poiObj)) {
                var poiList = poiObj as List<object>;
                if (poiList != null) {
                    foreach (object item in poiList) {
                        var dict = item as IDictionary<string, object>;
                        if (dict != null) result.Markers.Add(PoiMarker.FromFrpc(dict));
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Standard Web Mercator ground resolution (metres/pixel) at a latitude and zoom, 256px
        /// tiles - a close approximation of what mapy.com's own client measures directly off its
        /// view transform, and good enough to drive the "pixelSize" field.
        /// </summary>
        public static double PixelSizeMeters(double latitudeDegrees, double zoom) {
            const double earthCircumferenceOverTileSize = 156543.03392804097; // (2*pi*6378137) / 256
            return earthCircumferenceOverTileSize * Math.Cos(latitudeDegrees * Math.PI / 180.0) / Math.Pow(2, zoom);
        }

        /// <summary>WGS84 -&gt; global map pixel at a display zoom, the space the label/collision
        /// pass works in. Inverse of BoundingBox.FromCenter's forward projection.</summary>
        public static void ToGlobalPixels(double lon, double lat, int zoom, int tileSizePixels,
                                          out double globalX, out double globalY) {
            double mapSize = tileSizePixels * Math.Pow(2, zoom);
            globalX = (lon + 180.0) / 360.0 * mapSize;
            double sinLat = Math.Sin(lat * Math.PI / 180.0);
            globalY = (0.5 - Math.Log((1.0 + sinLat) / (1.0 - sinLat)) / (4.0 * Math.PI)) * mapSize;
        }

        /// <summary>Global map pixel -&gt; WGS84. Inverse of ToGlobalPixels.</summary>
        public static void FromGlobalPixels(double globalX, double globalY, int zoom, int tileSizePixels,
                                            out double lon, out double lat) {
            double mapSize = tileSizePixels * Math.Pow(2, zoom);
            lon = globalX / mapSize * 360.0 - 180.0;
            double y = 0.5 - globalY / mapSize;
            lat = 90.0 - 360.0 * Math.Atan(Math.Exp(-y * 2.0 * Math.PI)) / Math.PI;
        }
    }
}
