using System.Collections.Generic;

namespace MapRender.Poi {
    public sealed class PoiLookupResult {
        public List<PoiMarker> Markers = new List<PoiMarker>();
        public long Status;
        public string StatusMessage;

        /// <summary>The full decoded top-level struct, in case the server sends fields this
        /// client doesn't know about yet (e.g. something other than "poi" for vector-map text labels).</summary>
        public IDictionary<string, object> RawFields;
    }
}
