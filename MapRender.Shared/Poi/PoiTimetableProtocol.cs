using System;
using System.Collections.Generic;
using MapRender.Frpc;

namespace MapRender.Poi {
    /// <summary>
    /// The wire half of mapy.com's "jízdní řád" (timetable) call - a DIFFERENT endpoint from
    /// every other FRPC call this app makes (PoiAggProtocol/PoiDetailProtocol both use
    /// /poiagg), but the exact same magic bytes/framing/FrpcWriter+FrpcReader machinery -
    /// confirmed byte-for-byte against two real captures. See
    /// br4-research/poidata/POI-TRANSIT-STOPS-PLAN.md's "The full timetable: sheetIntervals on
    /// a DIFFERENT endpoint" section for the full byte-level writeup.
    /// </summary>
    public static class PoiTimetableProtocol {
        public const string FrpcMethod = "sheetIntervals";

        /// <summary>"jr" = jízdní řád - a separate FRPC service from /poiagg.</summary>
        public const string DefaultEndpoint = "https://mapy.com/api/jrpoifrpc/";

        /// <summary>
        /// Builds sheetIntervals(signId, lineId, direction, options). Every argument is already
        /// in hand from a prior detail() response by the time a caller wants this - signId is
        /// the tapped sign, lineId is PoiTransportLine.Id (pass verbatim - it's a scheme-specific
        /// string like "L19D1", not always numeric), direction is PoiTransportDeparture.Direction
        /// (1 or -1). Switching direction in the UI is just this same call with direction negated.
        /// </summary>
        public static byte[] BuildSheetIntervalsCall(long signId, string lineId, int direction) {
            var options = new Dictionary<string, object> {
                { "lang", new List<object> { "cs", "sk", "en" } },
            };
            var parameters = new List<object> { signId, lineId, direction, options };
            return FrpcWriter.BuildCall(FrpcMethod, parameters);
        }

        /// <summary>Parses a sheetIntervals response, mirroring PoiDetailProtocol.
        /// ParseDetailResponse's own shape.</summary>
        public static PoiTimetable ParseSheetIntervalsResponse(byte[] data) {
            if (data == null) throw new ArgumentNullException(nameof(data));
            FrpcMessage msg = FrpcReader.Decode(data);
            if (msg.Type != FrpcMessageType.Response)
                throw new FrpcParseException("Expected an FRPC Response message, got " + msg.Type);

            var root = msg.Value as IDictionary<string, object>;
            if (root == null)
                throw new FrpcParseException("FRPC response value was not a struct (got " +
                    (msg.Value == null ? "null" : msg.Value.GetType().Name) + ")");

            object sheetObj;
            if (!root.TryGetValue("sheet", out sheetObj))
                throw new FrpcParseException("FRPC sheetIntervals response had no 'sheet' field");
            var sheetDict = sheetObj as IDictionary<string, object>;
            if (sheetDict == null)
                throw new FrpcParseException("FRPC sheetIntervals response's 'sheet' field was not a struct");

            return PoiTimetable.FromFrpc(sheetDict);
        }
    }
}
