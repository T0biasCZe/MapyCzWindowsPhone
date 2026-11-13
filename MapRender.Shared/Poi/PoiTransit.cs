using System.Collections.Generic;

namespace MapRender.Poi {
    /// <summary>One physical stop pole/sign at a public-transport station - extend.signs[] from
    /// a "pubt" detail response. See br4-research/poidata/POI-TRANSIT-STOPS-PLAN.md for why
    /// Title here is NOT the stand designation (every sibling echoes the CLICKED sign's own
    /// title - a confirmed server-side bug) - only PoiDetail.Title (the root of a detail call
    /// made FOR that specific sign id) carries the real "H1"/"L2" designation.</summary>
    public sealed class PoiSign {
        public long Id;
        public double Lat;
        public double Lon;
        /// <summary>Buggy - see this class's own doc comment. Kept only because it's on the
        /// wire; do not use it to label a sibling sign.</summary>
        public string Title;
        public long TypeId;
    }

    /// <summary>One departure time - extend.transportlines[].lines[].departures[].times[].</summary>
    public sealed class PoiTransportTime {
        /// <summary>ISO 8601 with offset, e.g. "2026-09-04T22:09+02:00" - kept as the raw string
        /// since every real capture already carries the offset and nothing here needs to do
        /// timezone math, only display it.</summary>
        public string TimeIso;
        public long Trip;
    }

    /// <summary>One direction of one line - extend.transportlines[].lines[].departures[].</summary>
    public sealed class PoiTransportDeparture {
        /// <summary>1 or -1 - not a compass direction, just which of the line's two directions
        /// this is; matches sheetIntervals' own "direction" parameter verbatim.</summary>
        public int Direction;
        /// <summary>Which physical sign(s) this direction departs from - modeled as a list on
        /// the wire though every real capture has exactly one entry. Used to split "Z tohohle
        /// stanoviště" from "Z jiných stanovišť" against the tapped sign's own id.</summary>
        public List<long> SignIds = new List<long>();
        public string Terminus;
        public List<PoiTransportTime> Times = new List<PoiTransportTime>();
    }

    /// <summary>One line (route number) at this station - extend.transportlines[].lines[].</summary>
    public sealed class PoiTransportLine {
        /// <summary>sheetIntervals' own "lineId" parameter, passed back verbatim - a tram line
        /// looks like "L19D1", a bus line is often just a numeric string. Never reformat this,
        /// just forward it.</summary>
        public string Id;
        /// <summary>The rider-facing route number, e.g. "19" or "285".</summary>
        public string Title;
        public bool Night;
        public List<PoiTransportDeparture> Departures = new List<PoiTransportDeparture>();
    }

    /// <summary>One mode group at this station - extend.transportlines[] itself, e.g. all tram
    /// lines vs all bus lines through the same stop.</summary>
    public sealed class PoiTransportLineGroup {
        /// <summary>Rider-facing group name, e.g. "Tramvaje"/"Autobusy".</summary>
        public string Label;
        /// <summary>"tram"/"bus"/"trolleybus" etc.</summary>
        public string Type;
        /// <summary>True for the mode relevant to the specific sign that was tapped - the group
        /// PlacePage should open by default (e.g. tapping a tram pole opens Tramvaje even though
        /// the same response also lists every bus line through the wider station).</summary>
        public bool Primary;
        public List<PoiTransportLine> Lines = new List<PoiTransportLine>();
    }
}
