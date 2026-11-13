using System.Collections.Generic;
using MapyCzWpClientRT.Modules.Poi;

namespace MapyCzWpClientRT.Pages
{
    /// <summary>Frame.Navigate's parameter for StopMapPage - TRANSIT-UI-PLAN.md Screen 2.
    /// Signs already carry their resolved designation (StopSignsClient's own batch "description"
    /// fetch, made by the caller BEFORE navigating here) - StopMapPage itself makes no network
    /// call at all, see StopSignsModule's own doc comment.</summary>
    public sealed class StopMapNavigationArgs
    {
        public string StationTitle;
        public List<StopSignEntry> Signs;

        /// <summary>0 = no sign highlighted (reached from PlacePage's own "Zobrazit stanoviště"
        /// button) - otherwise the specific sign a ConnectionPage's own button was showing a
        /// timetable for.</summary>
        public long HighlightSignId;
    }
}
