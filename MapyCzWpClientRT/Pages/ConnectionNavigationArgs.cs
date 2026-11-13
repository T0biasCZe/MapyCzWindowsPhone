using System.Collections.Generic;
using MapRender.Poi;

namespace MapyCzWpClientRT.Pages
{
    /// <summary>Frame.Navigate's parameter for ConnectionPage - TRANSIT-UI-PLAN.md Screen 3.
    /// Built from a tapped row on PlacePage's transit variant. Lines is the WHOLE sibling mode
    /// group (e.g. every tram line, not just the tapped one) - TRANSIT-UI-PLAN.md's own "Line
    /// selector" section is explicit this is passed in rather than re-fetched, since PlacePage's
    /// own detail() response already has it; switching the line selector needs no new detail()
    /// call, only a new sheetIntervals() for the newly picked line/direction.</summary>
    public sealed class ConnectionNavigationArgs
    {
        public long SignId;

        /// <summary>The station name/designation - PlacePage's own HeaderBand.Title at the time
        /// of the tap (already the authoritative detail.Title, ♿ stripped - see PlacePage.xaml.
        /// cs's ApplyTransitDetail).</summary>
        public string StationTitle;

        /// <summary>Every line in the SAME mode group as the tapped row, always including the
        /// initially selected one. Sorted numerically by title where possible (PlacePage does
        /// this before navigating) - the strip TRANSIT-UI-PLAN.md's "Line selector" section
        /// describes.</summary>
        public List<PoiTransportLine> Lines;

        /// <summary>PoiTransportLine.Id of the tapped row's own line - forwarded verbatim to
        /// sheetIntervals, never reformatted (see that call's own doc comment).</summary>
        public string InitialLineId;
        public int InitialDirection;

        /// <summary>Every sign at this station (PlacePage's own PoiDetail.Signs at the time of
        /// the tap) - carried through so ConnectionPage's own "Zobrazit stanoviště" button can
        /// resolve designations and navigate to StopMapPage without a fresh detail() call.</summary>
        public List<PoiSign> Signs;
    }
}
