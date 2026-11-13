using System;
using System.Collections.Generic;
using MapRender.Frpc;

namespace MapRender.Poi {
    /// <summary>
    /// The wire half of mapy.com's /poiagg "detail" call - same endpoint, magic bytes, and
    /// FrpcWriter/FrpcReader machinery PoiAggProtocol already uses for "lookupbox", just a
    /// different FRPC method name. Reverse-engineered from two real captures (a "base" point POI
    /// and a "firm" business) - see br4-research/poidata/POI-DETAIL-PROTOCOL.md for the full
    /// byte-level writeup; this class only carries the parts needed to actually build/parse the
    /// call.
    /// </summary>
    public static class PoiDetailProtocol {
        public const string FrpcMethod = "detail";

        /// <summary>
        /// Builds detail(idType, id, options). idType/id are exactly PoiPlacement.Source/Id (the
        /// same values a lookupbox response already gave this POI) - see PoiPlacement.Source's
        /// own doc comment. options matched byte-for-byte between both real captures except one
        /// field: "query" (an empty string) only appeared on the firm call, not the base one -
        /// reproduced here as an unconditional empty string for firm, omitted for base, per the
        /// captures rather than a guess.
        /// </summary>
        public static byte[] BuildDetailCall(string source, long id) {
            var options = new Dictionary<string, object> {
                { "fetchPhoto", true },
                { "ratios", new List<object> { "default", "1x1", "16x9" } },
                { "wikimedia", true },
                { "lang", new List<object> { "cs", "sk", "en" } },
            };
            if (source == "firm") options["query"] = "";

            var parameters = new List<object> { source, id, options };
            return FrpcWriter.BuildCall(FrpcMethod, parameters);
        }

        /// <summary>Parses a detail response - live or replayed from a disk cache, mirroring
        /// PoiAggProtocol.ParseLookupResponse's own shape.</summary>
        public static PoiDetail ParseDetailResponse(byte[] data) {
            if (data == null) throw new ArgumentNullException(nameof(data));
            FrpcMessage msg = FrpcReader.Decode(data);
            if (msg.Type != FrpcMessageType.Response)
                throw new FrpcParseException("Expected an FRPC Response message, got " + msg.Type);

            var root = msg.Value as IDictionary<string, object>;
            if (root == null)
                throw new FrpcParseException("FRPC response value was not a struct (got " +
                    (msg.Value == null ? "null" : msg.Value.GetType().Name) + ")");

            object poiObj;
            if (!root.TryGetValue("poi", out poiObj))
                throw new FrpcParseException("FRPC detail response had no 'poi' field");
            var poiDict = poiObj as IDictionary<string, object>;
            if (poiDict == null)
                throw new FrpcParseException("FRPC detail response's 'poi' field was not a struct");

            return PoiDetail.FromFrpc(poiDict);
        }
    }
}
