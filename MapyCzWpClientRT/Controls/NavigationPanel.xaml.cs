using System;
using System.Collections.Generic;
using System.Globalization;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using MapRender.Route;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Controls
{
    /// <summary>Code-behind for the bottom nav overlay - see NavigationPanel.xaml's own doc
    /// comment for the design. Driven entirely over the bus (RoutePlanChanged/RoutePlanFailed/
    /// RoutePlanCleared) - same "a module never touches a platform type directly" discipline the
    /// map modules follow, even though this control itself isn't a module (same non-module
    /// wiring shape as SearchPanel).</summary>
    public sealed partial class NavigationPanel : UserControl
    {
        // Fallback only, used for the very first Show() before a layout pass has actually
        // measured the real content - the MHD itinerary preview varies in height (Ride vs. Walk
        // row counts, whether a "pak ..." next-leg row is present) unlike SearchPanel's own
        // fixed-height CardPanel, so NavRoot_SizeChanged below publishes the REAL height on every
        // layout change instead of trusting a single measured constant the way that control does.
        private const double PanelHeight = 76;

        private IModuleBus _bus;

        /// <summary>True for an MHD alternative - governs both the arrival label ("cil" vs.
        /// "prijezd") and, once live progress starts arriving, whether the arrival TIME stays
        /// pinned to the plan's own scheduled value (MHD - a real timetable entry) or gets
        /// recomputed from live remaining time (every other mode - see OnRouteProgressChanged).</summary>
        private bool _isTransit;

        /// <summary>The scheduled arrival text set by OnRoutePlanChanged - re-applied on every
        /// RouteProgressChanged tick for a transit plan, since that field must NOT be overwritten
        /// by "now + remaining time" the way the non-transit arrival is.</summary>
        private string _scheduledArrivalText;

        /// <summary>Whether ItineraryScrollViewer (the full leg-by-leg breakdown) is currently
        /// shown - real user request: "the ability to view individual steps/legs". Reset to
        /// collapsed on every fresh OnRoutePlanChanged (a new plan/alternative starts closed,
        /// same as SearchPanel's own drawer always opening tall) and on Hide().</summary>
        private bool _itineraryExpanded;

        private static readonly SolidColorBrush WhiteText = new SolidColorBrush(Colors.White);
        private static readonly SolidColorBrush DimText = new SolidColorBrush(Color.FromArgb(0xFF, 0xAA, 0xAA, 0xAA));
        private static readonly SolidColorBrush FaintLine = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));

        public NavigationPanel()
        {
            InitializeComponent();

            // See MapView's constructor / Platform/Loc.cs - no-op on a Czech device, English
            // otherwise. ItineraryToggleText is deliberately absent: its label carries a chevron
            // that flips with the expanded state, so it is composed in ItineraryToggleLabel().
            Loc.ApplyText(OffRouteText, "Nav_OffRoute");
            Loc.ApplyContent(NavEndButton, "Nav_EndButton");
        }

        public void Initialize(IModuleBus bus)
        {
            _bus = bus;
            bus.Subscribe<RoutePlanChanged>(OnRoutePlanChanged);
            bus.Subscribe<RoutePlanFailed>(_ => Hide());
            bus.Subscribe<RoutePlanCleared>(_ => Hide());
            bus.Subscribe<RouteProgressChanged>(OnRouteProgressChanged);
        }

        private void OnRoutePlanChanged(RoutePlanChanged msg)
        {
            if (msg.Plan == null || msg.AlternativeIndex < 0 || msg.AlternativeIndex >= msg.Plan.Alternatives.Count)
            {
                Hide();
                return;
            }

            RouteAlternative alt = msg.Plan.Alternatives[msg.AlternativeIndex];

            NavTimeText.Text = FormatDuration(alt.TotalTimeSeconds);
            NavDistanceText.Text = FormatDistance(alt.TotalLengthMeters);
            OffRouteText.Visibility = Visibility.Collapsed;

            // MHD has a real scheduled arrival (the last itinerary item's own arrivalISO) rather
            // than "now + totalTime" - a delayed/rescheduled connection's stated arrival can
            // differ from a naive now-plus-duration estimate, and the response already carries
            // the real value.
            _isTransit = alt.TransitItems != null && alt.TransitItems.Count > 0;
            DateTime parsed = default(DateTime);
            bool haveScheduledArrival = _isTransit && TryParseIso(alt.TransitItems[alt.TransitItems.Count - 1].ArrivalIso, out parsed);
            DateTime arrival = haveScheduledArrival ? parsed : DateTime.Now.AddSeconds(alt.TotalTimeSeconds);

            NavArrivalLabelText.Text = _isTransit
                ? Loc.S("Nav_ArrivalDestination", "cíl")
                : Loc.S("Nav_ArrivalTime", "příjezd");
            _scheduledArrivalText = arrival.ToString("HH:mm", CultureInfo.InvariantCulture);
            NavArrivalTimeText.Text = _scheduledArrivalText;

            // Seed the itinerary preview from the plan itself (first non-Transfer item, and the
            // one after it) - available immediately, before any GPS fix has been matched to a
            // leg. OnRouteProgressChanged takes over once live fixes start refining which item
            // is actually "current".
            if (_isTransit)
            {
                RouteTransitLeg first = null, second = null;
                foreach (RouteTransitLeg item in alt.TransitItems)
                {
                    if (item.Kind == RouteLegKind.Transfer) continue;
                    if (first == null) { first = item; continue; }
                    second = item;
                    break;
                }
                UpdateTransitDetail(first, second);

                BuildItineraryList(alt.TransitItems);
                ItineraryToggleHandle.Visibility = Visibility.Visible;
                _itineraryExpanded = false;
                ItineraryScrollViewer.Visibility = Visibility.Collapsed;
                ItineraryToggleText.Text = ItineraryToggleLabel(false);
            }
            else
            {
                TransitDetailPanel.Visibility = Visibility.Collapsed;
                TransitDetailPanel.Children.Clear();
                ItineraryToggleHandle.Visibility = Visibility.Collapsed;
                ItineraryScrollViewer.Visibility = Visibility.Collapsed;
                ItineraryListPanel.Children.Clear();
            }

            Show();
        }

        /// <summary>PHONE-ROUTE-UI-PLAN.md step 6 - RouteModule publishes this on every GPS fix
        /// while a plan is active (MapRender.Route.RouteProgress's result carried onto the bus).
        /// Swaps the static totals OnRoutePlanChanged set for live remaining time/distance; the
        /// arrival TIME only moves for non-transit modes (an MHD arrival is a scheduled value,
        /// not a "keep walking at this pace" estimate - re-deriving it from remaining time would
        /// drift away from the real timetable for no reason).</summary>
        private void OnRouteProgressChanged(RouteProgressChanged msg)
        {
            if (NavRoot.Visibility != Visibility.Visible) return; // no active plan shown right now

            NavTimeText.Text = FormatDuration(msg.TimeRemainingSeconds);
            NavDistanceText.Text = FormatDistance(msg.DistanceRemainingMeters);
            OffRouteText.Visibility = msg.OffRoute ? Visibility.Visible : Visibility.Collapsed;

            if (!_isTransit)
                NavArrivalTimeText.Text = DateTime.Now.AddSeconds(msg.TimeRemainingSeconds).ToString("HH:mm", CultureInfo.InvariantCulture);
            else
                NavArrivalTimeText.Text = _scheduledArrivalText; // pinned - see this method's own doc comment

            // A fix that hasn't resolved to a leg yet (both null - see RouteModule.
            // ResolveTransitItems) shouldn't blank out whatever the initial plan-based guess
            // already showed - only replace it once there's something real to replace it with.
            if (_isTransit && msg.CurrentTransitItem != null)
                UpdateTransitDetail(msg.CurrentTransitItem, msg.NextTransitItem);
        }

        /// <summary>Builds the "current leg" + "pak ..." next-leg preview - PHONE-ROUTE-UI-PLAN.md
        /// step 7. `current` null means nothing to show (a non-transit plan, or a transit plan
        /// with an empty itinerary - shouldn't happen on a real response, but degrade quietly
        /// rather than throw). A Walk `current` gets the same "pesky k ..." shape RoutePlanPage's
        /// own walk row uses, per the plan's "During a walk leg the panel switches to the car-
        /// style distance layout" note - Transfer items are never passed in here at all (see
        /// RouteModule.ResolveTransitItems), so there is no separate "Prestup" branch yet.</summary>
        private void UpdateTransitDetail(RouteTransitLeg current, RouteTransitLeg next)
        {
            TransitDetailPanel.Children.Clear();
            if (current == null)
            {
                TransitDetailPanel.Visibility = Visibility.Collapsed;
                return;
            }

            if (current.Kind == RouteLegKind.Ride)
            {
                TransitDetailPanel.Children.Add(TextRow(VehicleBadge(current.VehicleKind) + " " + current.RouteName +
                    (string.IsNullOrEmpty(current.Headsign) ? "" : Loc.S("Nav_Direction", "  směr ") + current.Headsign), 17, FontWeights.SemiBold, WhiteText));

                string boarding = Loc.S("Nav_BoardAt", "Nastupte na: ") + (current.StartStopName ?? "");
                string stand = !string.IsNullOrEmpty(current.BoardingStand) ? Loc.S("Nav_Stand", ", stanoviště ") + current.BoardingStand
                              : !string.IsNullOrEmpty(current.StartPlatform) ? ", " + current.StartPlatform : "";
                TransitDetailPanel.Children.Add(TextRow(boarding + stand, 14, FontWeights.Normal, WhiteText));
                TransitDetailPanel.Children.Add(TextRow(Loc.S("Nav_GetOff", "Vystoupit: ") + (current.EndStopName ?? ""), 14, FontWeights.Normal, WhiteText));

                // "za 3 zastávky" / "in 3 stops" - Czech needs three plural forms where English
                // needs two, so the RULE is per-language too (Loc.Plural), not just the noun.
                string stopsLine = current.StopsToAlight > 0
                    ? Loc.S("Nav_InStopsPrefix", "za ") + current.StopsToAlight + " " +
                      Loc.Plural("Nav_Stop", current.StopsToAlight, "zastávku", "zastávky", "zastávek")
                    : "";
                string arrivalTime = FormatTime(current.ArrivalIso);
                if (!string.IsNullOrEmpty(arrivalTime))
                    stopsLine = string.IsNullOrEmpty(stopsLine) ? arrivalTime : stopsLine + " · " + arrivalTime;
                if (!string.IsNullOrEmpty(stopsLine))
                    TransitDetailPanel.Children.Add(TextRow(stopsLine, 13, FontWeights.Normal, DimText));
            }
            else // Walk - car-style distance layout, per the plan's own note
            {
                TransitDetailPanel.Children.Add(TextRow("\U0001F6B6 " + Loc.S("Nav_WalkTo", "pěšky k ") +
                    (current.EndStopName ?? Loc.S("Nav_WalkToNextStop", "další zastávce")), 17, FontWeights.SemiBold, WhiteText));
                string arrivalTime = FormatTime(current.ArrivalIso);
                if (!string.IsNullOrEmpty(arrivalTime))
                    TransitDetailPanel.Children.Add(TextRow(Loc.S("Nav_WalkArrival", "příchod ") + arrivalTime, 13, FontWeights.Normal, DimText));
            }

            if (next != null)
            {
                TransitDetailPanel.Children.Add(new Windows.UI.Xaml.Shapes.Rectangle { Height = 1, Fill = FaintLine, Margin = new Thickness(0, 10, 0, 8) });

                string badge = next.Kind == RouteLegKind.Ride ? VehicleBadge(next.VehicleKind) + " " + next.RouteName : "\U0001F6B6";
                string headsign = next.Kind == RouteLegKind.Ride && !string.IsNullOrEmpty(next.Headsign) ? Loc.S("Nav_ThenDirection", " směr ") + next.Headsign : "";
                string standSuffix = next.Kind == RouteLegKind.Ride && !string.IsNullOrEmpty(next.BoardingStand) ? Loc.S("Nav_ThenStand", ", stan. ") + next.BoardingStand : "";
                string time = FormatTime(next.DepartureIso);

                TransitDetailPanel.Children.Add(TextRow(Loc.S("Nav_Then", "pak ") + badge + headsign + standSuffix +
                    (string.IsNullOrEmpty(time) ? "" : "   " + time), 14, FontWeights.Normal, DimText));
            }

            TransitDetailPanel.Visibility = Visibility.Visible;
        }

        private static TextBlock TextRow(string text, double fontSize, FontWeight weight, SolidColorBrush brush)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = fontSize,
                FontWeight = weight,
                Foreground = brush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
            };
        }

        private static string VehicleBadge(RouteVehicleKind kind)
        {
            switch (kind)
            {
                case RouteVehicleKind.Bus: return "\U0001F68C";
                case RouteVehicleKind.Tram: return "\U0001F68B";
                case RouteVehicleKind.Metro: return "Ⓜ";
                case RouteVehicleKind.Train: return "\U0001F686";
                default: return "•";
            }
        }

        private static string FormatTime(string iso)
        {
            DateTime dt;
            return TryParseIso(iso, out dt) ? dt.ToString("HH:mm", CultureInfo.InvariantCulture) : "";
        }

        private void Show()
        {
            NavRoot.Visibility = Visibility.Visible;
            PublishHeight(PanelHeight);
        }

        private void Hide()
        {
            NavRoot.Visibility = Visibility.Collapsed;
            OffRouteText.Visibility = Visibility.Collapsed;
            TransitDetailPanel.Visibility = Visibility.Collapsed;
            TransitDetailPanel.Children.Clear();
            ItineraryToggleHandle.Visibility = Visibility.Collapsed;
            ItineraryScrollViewer.Visibility = Visibility.Collapsed;
            ItineraryListPanel.Children.Clear();
            _itineraryExpanded = false;
            PublishHeight(0);
        }

        /// <summary>Flips the full itinerary open/closed - real user request: "the ability to view
        /// individual steps/legs". Content itself is already built (BuildItineraryList runs once
        /// per OnRoutePlanChanged, not on every tap), so this is just a Visibility flip plus the
        /// label/chevron swap.</summary>
        private void ItineraryToggleHandle_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true; // see NavRoot_Tapped's own doc comment - same reasoning
            _itineraryExpanded = !_itineraryExpanded;
            ItineraryScrollViewer.Visibility = _itineraryExpanded ? Visibility.Visible : Visibility.Collapsed;
            ItineraryToggleText.Text = ItineraryToggleLabel(_itineraryExpanded);
        }

        /// <summary>The label plus its own chevron. Built here rather than via x:Uid because the
        /// chevron is appended in code (it flips with the expanded state), so the text cannot be a
        /// single static resource value - the XAML's own literal is only ever a placeholder that
        /// OnRoutePlanChanged overwrites before the panel is ever shown.</summary>
        private static string ItineraryToggleLabel(bool expanded)
        {
            return Loc.S("Nav_ItineraryToggle", "Zastávky a přestupy") + (expanded ? " ▴" : " ▾");
        }

        /// <summary>Builds the full leg-by-leg breakdown (ItineraryListPanel) - real user request:
        /// "make the bottom drawer expandable ... show times, distances etc of each leg". Skips
        /// Transfer items (no useful fields on one yet, same treatment OnRoutePlanChanged's own
        /// first/second preview already gives them) - every Ride/Walk item gets one row, built
        /// once here rather than per-tap since the itinerary itself doesn't change between GPS
        /// ticks (only OnRouteProgressChanged's separate current/next preview does).</summary>
        private void BuildItineraryList(List<RouteTransitLeg> items)
        {
            ItineraryListPanel.Children.Clear();
            foreach (RouteTransitLeg leg in items)
            {
                if (leg.Kind == RouteLegKind.Transfer) continue;
                ItineraryListPanel.Children.Add(BuildLegRow(leg));
            }
        }

        /// <summary>One leg's row in the expanded itinerary: a tappable header (route/badge, stop
        /// names, departure-arrival time range, distance) and, for a Ride leg only (a Walk leg has
        /// no per-stop schedule to show), its own per-stop sub-list - collapsed until tapped, real
        /// user request: "expand the specific leg even more, and see at what time it will be at
        /// each station/stop".</summary>
        private FrameworkElement BuildLegRow(RouteTransitLeg leg)
        {
            var container = new StackPanel { Margin = new Thickness(0, 8, 0, 8) };

            bool expandable = leg.Kind == RouteLegKind.Ride && leg.RiddenStops.Count > 0;
            var stopsPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(14, 6, 0, 0) };
            bool stopsExpanded = false;

            string badge = leg.Kind == RouteLegKind.Ride ? VehicleBadge(leg.VehicleKind) + " " + leg.RouteName : "\U0001F6B6";
            string headline = leg.Kind == RouteLegKind.Ride
                ? badge + (string.IsNullOrEmpty(leg.Headsign) ? "" : Loc.S("Nav_Direction", "  směr ") + leg.Headsign)
                : badge + " " + Loc.S("Nav_WalkTo", "pěšky k ") + (leg.EndStopName ?? Loc.S("Nav_WalkToNextStop", "další zastávce"));

            var headerRow = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var headerText = new StackPanel();
            headerText.Children.Add(TextRow(headline, 15, FontWeights.SemiBold, WhiteText));
            string fromTo = leg.Kind == RouteLegKind.Ride
                ? (leg.StartStopName ?? "") + " → " + (leg.EndStopName ?? "")
                : FormatDistance(leg.DistanceMeters);
            headerText.Children.Add(TextRow(fromTo, 13, FontWeights.Normal, DimText));
            Grid.SetColumn(headerText, 0);
            headerRow.Children.Add(headerText);

            string timeRange = FormatTime(leg.DepartureIso);
            string arrival = FormatTime(leg.ArrivalIso);
            if (!string.IsNullOrEmpty(arrival)) timeRange = string.IsNullOrEmpty(timeRange) ? arrival : timeRange + "–" + arrival;
            var timeText = TextRow((expandable ? "▸ " : "") + timeRange, 13, FontWeights.Normal, DimText);
            timeText.TextAlignment = TextAlignment.Right;
            Grid.SetColumn(timeText, 1);
            headerRow.Children.Add(timeText);

            if (expandable)
            {
                headerRow.Tapped += (s, e) =>
                {
                    e.Handled = true;
                    stopsExpanded = !stopsExpanded;
                    stopsPanel.Visibility = stopsExpanded ? Visibility.Visible : Visibility.Collapsed;
                    timeText.Text = (stopsExpanded ? "▾ " : "▸ ") + timeRange;
                };

                foreach (RouteTripStop stop in leg.RiddenStops)
                {
                    string t = FormatTime(stop.ArrivalIso);
                    if (string.IsNullOrEmpty(t)) t = FormatTime(stop.DepartureIso);
                    stopsPanel.Children.Add(TextRow((string.IsNullOrEmpty(t) ? "--:--" : t) + "  " + (stop.StopName ?? ""),
                        13, FontWeights.Normal, DimText));
                }
            }

            container.Children.Add(headerRow);
            if (expandable) container.Children.Add(stopsPanel);
            return container;
        }

        private void PublishHeight(double height)
        {
            // Same convention SearchPanel's own drawer/card already use - lets GpsButtonModule
            // (or anything else bottom-anchored) shift up while this panel is showing.
            _bus?.Publish(new BottomPanelHeightChanged { Height = height });
        }

        /// <summary>Publishes the REAL measured height on every layout change while visible - see
        /// PanelHeight's own doc comment for why a fixed constant isn't good enough once the
        /// variable-height MHD itinerary preview can be showing.</summary>
        private void NavRoot_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (NavRoot.Visibility == Visibility.Visible) PublishHeight(e.NewSize.Height);
        }

        /// <summary>Swallows a tap on the panel itself - see SearchPanel.RootPanel_Tapped's own
        /// doc comment for why this matters: without it, a tap that lands over a POI icon's
        /// screen position underneath would fire both this panel's row AND that icon's own tap.</summary>
        private void NavRoot_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
        }

        private void NavEndButton_Click(object sender, RoutedEventArgs e)
        {
            _bus?.Publish(new RoutePlanCleared());
            Hide();
        }

        private static bool TryParseIso(string iso, out DateTime result)
        {
            return DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out result);
        }

        // Units are localizable even though cs/en happen to agree on all four today - they are
        // resource-backed so a future language that does NOT agree (or a British "hr"/"m"
        // preference) is a resw edit rather than a code change. InvariantCulture stays on the
        // NUMBER formatting regardless: this app's decimal separators feed URLs and FRPC payloads
        // elsewhere, and a comma there is a real bug, not a display preference.
        private static string FormatDuration(double seconds)
        {
            int minutes = (int)Math.Round(seconds / 60.0);
            string min = Loc.S("Nav_UnitMinutes", " min");
            if (minutes < 60) return minutes + min;
            return (minutes / 60) + Loc.S("Nav_UnitHours", " h ") + (minutes % 60) + min;
        }

        private static string FormatDistance(double meters)
        {
            if (meters < 1000) return ((int)Math.Round(meters)) + Loc.S("Nav_UnitMeters", " m");
            return (meters / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + Loc.S("Nav_UnitKilometers", " km");
        }
    }
}
