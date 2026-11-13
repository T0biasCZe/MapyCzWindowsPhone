using System;
using System.Collections.Generic;
using MapRender.Frpc;

namespace MapRender.Poi {
    /// <summary>One entry of a description() response's "poi" array - just enough to resolve a
    /// sign's real stand designation, nothing else this call returns is needed yet (see
    /// PoiDescriptionProtocol's own doc comment for why the fuller per-sign summary shape isn't
    /// modeled).</summary>
    public sealed class PoiSignDesignation {
        public long Id;
        /// <summary>The FULL title ("Sad B. Němcové 4", "Svinov mosty H1 ♿") - a caller strips
        /// the common station-name prefix (and the ♿ marker) itself, since this class has no
        /// idea what that prefix is for an arbitrary batch. See Modules/Poi/StopSignsClient.cs.</summary>
        public string Title;
    }

    /// <summary>
    /// The wire half of mapy.com's batch "description" call - same /poiagg endpoint/framing as
    /// PoiDetailProtocol's "detail" (confirmed byte-for-byte against a real capture, working
    /// around that capture's own corruption - see br4-research/poidata/POI-TRANSIT-STOPS-PLAN.md's
    /// "CORRECTION" section), but takes a LIST of pubt ids and returns one resolved title per id
    /// in a single round trip - this is what lets StopSignsModule label every sign at a station
    /// without an N-request fan-out.
    /// </summary>
    public static class PoiDescriptionProtocol {
        public const string FrpcMethod = "description";

        /// <summary>
        /// Builds description({pubt: [id, ...]}, options). The options struct's exact 6 keys
        /// (including an empty "query") were recovered by hand from a capture whose own 0x00
        /// bytes were silently dropped by the capture tool - see POI-TRANSIT-STOPS-PLAN.md's
        /// "CORRECTION" section for the full byte-level reconstruction. Only "pubt" is
        /// parameterized here; every other option is fixed, matching the confirmed capture.
        /// </summary>
        public static byte[] BuildDescriptionCall(IEnumerable<long> pubtIds) {
            var idList = new List<object>();
            foreach (long id in pubtIds) idList.Add(id);

            var idsStruct = new Dictionary<string, object> { { "pubt", idList } };
            var options = new Dictionary<string, object> {
                { "fetchPhoto", true },
                { "ratios", new List<object> { "1x1" } },
                { "lang", new List<object> { "cs", "sk", "en" } },
                { "query", "" },
                { "reviews", true },
                { "wikimedia", true },
            };

            var parameters = new List<object> { idsStruct, options };
            return FrpcWriter.BuildCall(FrpcMethod, parameters);
        }

        /// <summary>Parses a description response - "poi" is an ARRAY here (one entry per
        /// requested id), unlike detail()'s single struct - see PoiDetailProtocol.
        /// ParseDetailResponse for the sibling call this otherwise mirrors.</summary>
        public static List<PoiSignDesignation> ParseDescriptionResponse(byte[] data) {
            if (data == null) throw new ArgumentNullException(nameof(data));
            FrpcMessage msg = FrpcReader.Decode(data);
            if (msg.Type != FrpcMessageType.Response)
                throw new FrpcParseException("Expected an FRPC Response message, got " + msg.Type);

            var root = msg.Value as IDictionary<string, object>;
            if (root == null)
                throw new FrpcParseException("FRPC response value was not a struct (got " +
                    (msg.Value == null ? "null" : msg.Value.GetType().Name) + ")");

            var result = new List<PoiSignDesignation>();
            object poiObj;
            if (root.TryGetValue("poi", out poiObj)) {
                var list = poiObj as List<object>;
                if (list != null) {
                    foreach (object item in list) {
                        var entry = item as IDictionary<string, object>;
                        if (entry == null) continue;
                        var designation = new PoiSignDesignation();
                        object id, title;
                        if (entry.TryGetValue("id", out id)) designation.Id = ToLong(id);
                        if (entry.TryGetValue("title", out title)) designation.Title = title as string;
                        result.Add(designation);
                    }
                }
            }
            return result;
        }

        private static long ToLong(object value) {
            return value == null ? 0 : Convert.ToInt64(value);
        }
    }
}
