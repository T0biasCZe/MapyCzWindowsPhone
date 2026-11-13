using System;
using System.Collections.Generic;
using System.Globalization;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;
using Windows.UI.Xaml.Shapes;
using MapRender.Route;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Modules.Route;
using MapyCzWpClientRT.Modules.Search;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Pages
{
    /// <summary>PHONE-ROUTE-UI-PLAN.md screen 2 - see RoutePlanPage.xaml's own comment for the
    /// two-state (form/results) shape. Runs the FRPC calls DIRECTLY via RoutePlannerClient - this
    /// page is not itself a map module, so it has no Bus of its own (PlanRouteRequested exists
    /// for a future "route to here" map action, not this flow). "Jet touto trasou" hands the
    /// already-fetched plan to MapPage's RouteModule via Platform.PendingRoutePlan - see that
    /// class's own doc comment for why a navigation parameter can't do this.</summary>
    public sealed partial class RoutePlanPage : Page, IBackPressOverride
    {
        private static readonly SolidColorBrush DarkText = new SolidColorBrush(Color.FromArgb(255, 0x20, 0x20, 0x20));
        private static readonly SolidColorBrush GrayText = new SolidColorBrush(Colors.Gray);
        private static readonly SolidColorBrush Hairline = new SolidColorBrush(Color.FromArgb(0x22, 0, 0, 0));
        private static readonly SolidColorBrush Transparent = new SolidColorBrush(Colors.Transparent);

        // Plain struct instead of a C#7 tuple - this project's toolchain has no System.ValueTuple
        // (same gap HillshadeModule/LabelModule already worked around).
        private struct ModeInfo
        {
            public int Criterion;
            public string Icon;
            public string Label;
            public ModeInfo(int criterion, string icon, string label) { Criterion = criterion; Icon = icon; Label = label; }
        }

        /// <summary>The 5 confirmed criterions - no sub-variants, no bezky, per the format doc.
        /// Built as a property rather than a static initializer because the labels are localized:
        /// a static field would capture them once at type-init, which is harmless today (the
        /// language cannot change while the app runs) but is a trap the moment an in-app picker
        /// exists. Called once per BuildModePanel, so the allocation is irrelevant.</summary>
        private static ModeInfo[] Modes
        {
            get
            {
                return new[]
                {
                    new ModeInfo(132, "\U0001F6B6", Loc.S("Route_ModeWalk", "Pesky")),
                    new ModeInfo(121, "\U0001F6B2", Loc.S("Route_ModeBike", "Na kole")),
                    new ModeInfo(111, "\U0001F697", Loc.S("Route_ModeCar", "Autem")),
                    new ModeInfo(200, "\U0001F68C", Loc.S("Route_ModePublicTransport", "MHD")),
                    new ModeInfo(144, "⛵", Loc.S("Route_ModeBoat", "Lodi")),
                };
            }
        }

        private struct WaypointChoice
        {
            public string Name;
            public string Subtitle;
            public double Lat, Lon;
            public long Id;
            public string Source;
        }

        /// <summary>Plain two-way choice - Baťůžek's Home/Work integration was reverted the same
        /// day it was added (2026-09-13): the user corrected that Home/Work aren't a separate
        /// slot/concept at all (see BackpackRecord.Title's own doc comment), which leaves no
        /// single well-defined "home" record to resolve here any more. A richer "pick from
        /// favourites" flow could replace this later; not built until asked for.</summary>
        private enum StartMode { Gps, Custom }

        private readonly IBackgroundRunner _background;
        private readonly IDispatcher _ui;
        private readonly DispatcherTimer _suggestDebounce;
        private readonly Dictionary<int, Border> _modeBorders = new Dictionary<int, Border>();

        private RoutePlanNavigationArgs _args;
        private WaypointChoice _dest;
        private WaypointChoice? _customStart;
        private StartMode _startMode;

        private int _criterion = 132;
        private DateTime? _chosenDepartureLocal;
        private string _pendingSuggestPhrase;
        private long _suggestRequestId;

        private int _ptIndex;
        private string _lastPtDepartureIso;

        public RoutePlanPage()
        {
            InitializeComponent();
            _background = new BackgroundRunner(new DebugLog());
            _ui = new PhoneDispatcher(Dispatcher);
            _suggestDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _suggestDebounce.Tick += SuggestDebounce_Tick;

            // Static labels only - everything else on this page is built (and localized) on
            // demand. No-ops on a Czech phone; see Platform/Loc.cs.
            Loc.ApplyText(FromLabel, "Route_FromLabel");
            Loc.ApplyText(StartGpsText, "Route_MyLocation");
            Loc.ApplyText(ToLabel, "Route_ToLabel");
            Loc.ApplyText(TransportLabel, "Route_TransportLabel");
            Loc.ApplyText(DepartureLabel, "Route_DepartureLabel");
            Loc.ApplyText(DateTimeText, "Route_DepartureNow");
            Loc.ApplyContent(SearchButton, "Route_SearchButton");
            Loc.ApplyContent(WalkTouristCheckBox, "Route_WalkTouristOption");
            Loc.ApplyContent(EditButton, "Route_EditButton");
            StartSuggestBox.PlaceholderText = Loc.S("Route_SuggestPlaceholder", "Hledat místo…");
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            _args = e.Parameter as RoutePlanNavigationArgs;
            if (_args == null) { Frame.GoBack(); return; }

            HeaderBand.Title = Loc.S("Route_Title", "Naplanovat trasu");

            _dest = new WaypointChoice { Name = _args.DestName, Lat = _args.DestLat, Lon = _args.DestLon, Id = _args.DestId, Source = _args.DestSource };
            DestNameText.Text = _dest.Name;
            DestSubtitleText.Text = "";

            _startMode = LastKnownGps.HasFix ? StartMode.Gps : StartMode.Custom;
            RefreshStartVisual();

            BuildModePanel();
            SelectMode(_criterion);

            FormRoot.Visibility = Visibility.Visible;
            ResultsRoot.Visibility = Visibility.Collapsed;
        }

        /// <summary>IBackPressOverride - results -> form -> PlacePage, per the plan's own "Flow"
        /// section (the hardware back button should unwind one state at a time, not skip past the
        /// form straight to PlacePage). Only consumes the press while results are showing.</summary>
        public bool TryHandleBackPress()
        {
            if (ResultsRoot.Visibility != Visibility.Visible) return false;
            EditButton_Click(this, null);
            return true;
        }

        // ---- start point --------------------------------------------------------------------

        private WaypointChoice? ResolveStart()
        {
            if (_startMode == StartMode.Gps && LastKnownGps.HasFix)
            {
                return new WaypointChoice
                {
                    Name = Loc.S("Route_MyLocation", "Moje poloha"),
                    Lat = LastKnownGps.Latitude,
                    Lon = LastKnownGps.Longitude,
                    // No captured request has ever used a raw GPS point as a waypoint (every
                    // capture so far starts from a real addr/pubt/firm hit) - id=0/source=""
                    // is an unverified placeholder, not something proven against a real
                    // response. Flagging this rather than pretending it's confirmed.
                    Id = 0,
                    Source = "",
                };
            }
            return _customStart;
        }

        private void RefreshStartVisual()
        {
            bool hasGps = LastKnownGps.HasFix;
            StartGpsRow.Opacity = hasGps ? 1.0 : 0.4;
            StartGpsRadio.Text = _startMode == StartMode.Gps && hasGps ? "◉" : "○";
            StartCustomRadio.Text = _startMode == StartMode.Custom || !hasGps ? "◉" : "○";
            StartCustomText.Text = _customStart.HasValue ? _customStart.Value.Name : Loc.S("Route_EnterPlace", "Zadat misto...");
        }

        private void StartGpsRow_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (!LastKnownGps.HasFix) return;
            _startMode = StartMode.Gps;
            HideStartSuggest();
            RefreshStartVisual();
        }

        private void StartCustomRow_Tapped(object sender, TappedRoutedEventArgs e)
        {
            _startMode = StartMode.Custom;
            StartSuggestBox.Visibility = Visibility.Visible;
            StartSuggestBox.Focus(FocusState.Programmatic);
            RefreshStartVisual();
        }

        private void HideStartSuggest()
        {
            StartSuggestBox.Visibility = Visibility.Collapsed;
            StartSuggestListPanel.Visibility = Visibility.Collapsed;
            StartSuggestListPanel.Children.Clear();
        }

        private void StartSuggestBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _pendingSuggestPhrase = StartSuggestBox.Text;
            _suggestDebounce.Stop();
            if (string.IsNullOrWhiteSpace(_pendingSuggestPhrase))
            {
                StartSuggestListPanel.Visibility = Visibility.Collapsed;
                return;
            }
            _suggestDebounce.Start();
        }

        private void SuggestDebounce_Tick(object sender, object e)
        {
            _suggestDebounce.Stop();
            RunStartSuggest(_pendingSuggestPhrase);
        }

        private void RunStartSuggest(string phrase)
        {
            long requestId = ++_suggestRequestId;
            // No live map view on this page to bias toward - the destination's own position is
            // the only geographic hint available, and is usually near where the user actually is.
            double lon = _dest.Lon, lat = _dest.Lat;
            double userLat = LastKnownGps.HasFix ? LastKnownGps.Latitude : 0;
            double userLon = LastKnownGps.HasFix ? LastKnownGps.Longitude : 0;

            _background.Run("Route start suggest " + phrase, () =>
            {
                List<SuggestItem> items = SuggestClient.SearchSuggest(phrase, lon, lat, 14, userLat, userLon, 0);
                _ui.RunOnUiThread(() =>
                {
                    if (requestId != _suggestRequestId) return; // superseded by a newer keystroke
                    ShowStartSuggestions(items);
                });
            }, ex => { /* graceful miss - nothing to show */ });
        }

        private void ShowStartSuggestions(List<SuggestItem> items)
        {
            StartSuggestListPanel.Children.Clear();

            var usable = new List<SuggestItem>();
            if (items != null)
                foreach (SuggestItem it in items)
                    // Routing needs BOTH id+source (HasRouteTarget - see SuggestClient's own doc
                    // comment on why this is a superset of HasPlaceId) AND a real position
                    // (HasPosition - a "query" text-suggestion hit carries 0/0, useless for a
                    // waypoint's own geometry code).
                    if (it != null && it.HasRouteTarget && it.HasPosition) usable.Add(it);

            if (usable.Count == 0) { StartSuggestListPanel.Visibility = Visibility.Collapsed; return; }

            foreach (SuggestItem item in usable)
            {
                SuggestItem captured = item;
                var row = new Grid { Margin = new Thickness(0, 8, 0, 8), Background = Transparent };
                var stack = new StackPanel();
                stack.Children.Add(new TextBlock { Text = item.Text ?? "", FontSize = 16, Foreground = DarkText, TextWrapping = TextWrapping.Wrap });
                if (!string.IsNullOrEmpty(item.Subtitle))
                    stack.Children.Add(new TextBlock { Text = item.Subtitle, FontSize = 12, Foreground = GrayText, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap });
                row.Children.Add(stack);
                row.Tapped += (s, e) => HandleStartSuggestionTapped(captured);
                StartSuggestListPanel.Children.Add(row);
                StartSuggestListPanel.Children.Add(new Rectangle { Height = 1, Fill = Hairline });
            }

            StartSuggestListPanel.Visibility = Visibility.Visible;
        }

        private void HandleStartSuggestionTapped(SuggestItem item)
        {
            _customStart = new WaypointChoice
            {
                Name = item.Text,
                Subtitle = item.Subtitle,
                Lat = item.Lat,
                Lon = item.Lon,
                Id = item.RouteId,
                Source = item.RouteSource,
            };
            _startMode = StartMode.Custom;
            StartSuggestBox.Text = item.Text;
            StartSuggestListPanel.Visibility = Visibility.Collapsed;
            StartSuggestListPanel.Children.Clear();
            RefreshStartVisual();
        }

        private void SwapButton_Click(object sender, RoutedEventArgs e)
        {
            WaypointChoice? resolvedStart = ResolveStart();
            if (resolvedStart == null) return; // nothing to swap yet

            WaypointChoice oldDest = _dest;
            _dest = resolvedStart.Value;
            DestNameText.Text = _dest.Name;
            DestSubtitleText.Text = _dest.Subtitle ?? "";

            _customStart = oldDest;
            _startMode = StartMode.Custom;
            StartSuggestBox.Text = oldDest.Name;
            HideStartSuggest();
            RefreshStartVisual();
        }

        // ---- mode picker ----------------------------------------------------------------------

        private void BuildModePanel()
        {
            ModePanel.Children.Clear();
            _modeBorders.Clear();
            foreach (var m in Modes)
            {
                var text = new TextBlock { Text = m.Icon, FontSize = 24, HorizontalAlignment = HorizontalAlignment.Center };
                var border = new Border
                {
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 0, 8, 0),
                    CornerRadius = new CornerRadius(4),
                    Background = Transparent,
                    BorderBrush = DarkText,
                    BorderThickness = new Thickness(0),
                    Tag = m.Criterion,
                    Child = text,
                };
                border.Tapped += ModeBorder_Tapped;
                ModePanel.Children.Add(border);
                _modeBorders[m.Criterion] = border;
            }
        }

        private void ModeBorder_Tapped(object sender, TappedRoutedEventArgs e)
        {
            SelectMode((int)((FrameworkElement)sender).Tag);
        }

        /// <summary>The two walking criterions - see PHONE-ROUTE-PLANNING-FORMAT.md §3. The mode
        /// tab itself carries 132 (this app's long-standing default, and mapy.cz's own), and the
        /// "tourist" checkbox is what actually picks between them.</summary>
        private const int WalkFastCriterion = 131;
        private const int WalkTouristCriterion = 132;

        /// <summary>Criterions are blocked by mode: 11x car, 12x bike, 13x foot, 144 boat, 200 PT
        /// (the format doc's own grouping, corroborated by every response's planableCriterions).
        /// Used instead of plain equality because the foot block now has TWO members the UI can
        /// produce, while _modeBorders is still keyed by the ONE value its tab was built with -
        /// without this, switching to 131 would leave the walk tab looking unselected.</summary>
        private static bool SameModeFamily(int a, int b) { return a / 10 == b / 10; }

        private static bool IsWalk(int criterion) { return criterion / 10 == 13; }

        private void SelectMode(int criterion)
        {
            // A tap on the walk tab arrives as 132 (the tab's Tag); which walk variant that
            // actually means is the checkbox's call, so resolve it here rather than at the tap.
            if (IsWalk(criterion))
                criterion = WalkTouristCheckBox.IsChecked == true ? WalkTouristCriterion : WalkFastCriterion;

            _criterion = criterion;
            foreach (KeyValuePair<int, Border> kv in _modeBorders)
                kv.Value.BorderThickness = new Thickness(SameModeFamily(kv.Key, criterion) ? 2 : 0);
            DateTimePanel.Visibility = criterion == 200 ? Visibility.Visible : Visibility.Collapsed;
            WalkTouristCheckBox.Visibility = IsWalk(criterion) ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>Reads IsChecked off the sender rather than the x:Name field: a XAML-declared
        /// IsChecked="True" raises Checked while InitializeComponent is still running, at which
        /// point the generated field may not be assigned yet.</summary>
        private void WalkTouristCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsWalk(_criterion)) return; // checkbox governs the walk criterion only
            _criterion = ((CheckBox)sender).IsChecked == true ? WalkTouristCriterion : WalkFastCriterion;
        }

        // ---- departure time (MHD only) ---------------------------------------------------------

        private void DateTimeRow_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (DateTimePickerPanel.Visibility == Visibility.Visible)
            {
                DateTimePickerPanel.Visibility = Visibility.Collapsed;
                return;
            }
            DateTime seed = _chosenDepartureLocal ?? DateTime.Now;
            DepartureDatePicker.Date = new DateTimeOffset(seed);
            DepartureTimePicker.Time = seed.TimeOfDay;
            DateTimePickerPanel.Visibility = Visibility.Visible;
        }

        private void DateTimeOk_Click(object sender, RoutedEventArgs e)
        {
            DateTimeOffset d = DepartureDatePicker.Date;
            TimeSpan t = DepartureTimePicker.Time;
            _chosenDepartureLocal = new DateTime(d.Year, d.Month, d.Day) + t;
            DateTimeText.Text = _chosenDepartureLocal.Value.ToString("d.M. HH:mm", CultureInfo.InvariantCulture);
            DateTimePickerPanel.Visibility = Visibility.Collapsed;
            // A manually chosen time RESETS paging back to the live center for that moment - see
            // the format doc's "explicit datetime, index can still be used too" correction; this
            // just means a fresh search (index 0), which SearchButton_Click already does.
            _ptIndex = 0;
        }

        // ---- search ----------------------------------------------------------------------------

        private static RouteRequestWaypoint ToWaypoint(WaypointChoice c)
        {
            return new RouteRequestWaypoint { Id = c.Id, Source = c.Source ?? "", Lon = c.Lon, Lat = c.Lat };
        }

        private static RouteRequestOptions BuildOptions(int criterion, DateTime? departureLocal, int index)
        {
            var options = new RouteRequestOptions
            {
                UseTraffic = criterion == 111,
                AvoidFerries = false,
                Alter = criterion == 200 ? (bool?)null : true,     // PT omits "alter" entirely - see the format doc
                Departure = criterion == 144 ? (bool?)null : true, // boat omits "departure" entirely
            };
            if (criterion == 200)
            {
                options.DateTimeLocal = departureLocal; // null = "now", matches the protocol's own omit-means-now semantics
                options.Index = index;
            }
            return options;
        }

        private void SearchButton_Click(object sender, RoutedEventArgs e)
        {
            WaypointChoice? start = ResolveStart();
            if (start == null)
            {
                FormStatusText.Text = Loc.S("Route_NeedStart", "Zadejte, odkud vyrazite.");
                return;
            }

            FormStatusText.Text = Loc.S("Route_Searching", "Hledam trasu...");
            SearchButton.IsEnabled = false;

            if (_criterion == 200)
            {
                _ptIndex = 0;
                _lastPtDepartureIso = null;
                FetchPt(start.Value, _dest, 0);
            }
            else
            {
                FetchList(start.Value, _dest, _criterion);
            }
        }

        private void FetchList(WaypointChoice start, WaypointChoice dest, int criterion)
        {
            var waypoints = new List<RouteRequestWaypoint> { ToWaypoint(start), ToWaypoint(dest) };
            RouteRequestOptions options = BuildOptions(criterion, null, 0);

            _background.Run("Route plan (list)", () =>
            {
                RoutePlan plan = RoutePlannerClient.Plan(waypoints, criterion, options);
                _ui.RunOnUiThread(() =>
                {
                    SearchButton.IsEnabled = true;
                    if (plan == null || plan.Alternatives.Count == 0)
                    {
                        FormStatusText.Text = Loc.S("Route_PlanFailed", "Trasu se nepodarilo naplanovat.");
                        return;
                    }
                    FormStatusText.Text = "";
                    ShowListResults(plan, start, dest, criterion);
                });
            }, ex => _ui.RunOnUiThread(() =>
            {
                SearchButton.IsEnabled = true;
                FormStatusText.Text = Loc.S("Route_PlanFailed", "Trasu se nepodarilo naplanovat.");
            }));
        }

        private void FetchPt(WaypointChoice start, WaypointChoice dest, int index)
        {
            var waypoints = new List<RouteRequestWaypoint> { ToWaypoint(start), ToWaypoint(dest) };
            RouteRequestOptions options = BuildOptions(200, _chosenDepartureLocal, index);

            _background.Run("Route plan (PT)", () =>
            {
                RoutePlan plan = RoutePlannerClient.Plan(waypoints, 200, options);
                _ui.RunOnUiThread(() =>
                {
                    SearchButton.IsEnabled = true;
                    if (plan == null || plan.Alternatives.Count == 0)
                    {
                        FormStatusText.Text = Loc.S("Route_ConnectionNotFound", "Spojeni se nepodarilo najit.");
                        return;
                    }

                    RouteAlternative alt = plan.Alternatives[0];
                    string departureIso = alt.TransitItems != null && alt.TransitItems.Count > 0
                        ? alt.TransitItems[0].DepartureIso : null;

                    // Paging glitch guard, matching mapy.cz's own web frontend (see the format
                    // doc): "datetime" is regenerated as "now" on every request, so which
                    // connection a given index resolves to can drift between clicks - a page
                    // request can come back with the SAME connection already on screen. Just
                    // don't move the displayed card when that happens.
                    if (_lastPtDepartureIso != null && departureIso != null && departureIso == _lastPtDepartureIso)
                    {
                        FormStatusText.Text = "";
                        return;
                    }

                    _lastPtDepartureIso = departureIso;
                    _ptIndex = index;
                    FormStatusText.Text = "";
                    ShowPtResult(plan, start, dest);
                });
            }, ex => _ui.RunOnUiThread(() =>
            {
                SearchButton.IsEnabled = true;
                FormStatusText.Text = Loc.S("Route_ConnectionNotFound", "Spojeni se nepodarilo najit.");
            }));
        }

        // ---- results: car/bike/walk/boat list -------------------------------------------------

        private void ShowListResults(RoutePlan plan, WaypointChoice start, WaypointChoice dest, int criterion)
        {
            FormRoot.Visibility = Visibility.Collapsed;
            ResultsRoot.Visibility = Visibility.Visible;
            ResultsSummaryText.Text = start.Name + " -> " + dest.Name;
            ResultsModeText.Text = ModeLabel(criterion);

            ResultsListPanel.Children.Clear();
            for (int i = 0; i < plan.Alternatives.Count; i++)
            {
                int index = i;
                Border card = BuildListCard(plan.Alternatives[i]);
                card.Tapped += (s, e) => SelectAndGo(plan, index, criterion);
                ResultsListPanel.Children.Add(card);
            }
        }

        private static Border BuildListCard(RouteAlternative alt)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = FormatDuration(alt.TotalTimeSeconds) + "      " + FormatDistance(alt.TotalLengthMeters),
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                Foreground = DarkText,
            });
            if (alt.Altitude != null && (alt.Altitude.GainMeters > 0 || alt.Altitude.LossMeters > 0))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = "↑" + (int)Math.Round(alt.Altitude.GainMeters) + " m  ↓" + (int)Math.Round(alt.Altitude.LossMeters) + " m",
                    FontSize = 14,
                    Foreground = GrayText,
                    Margin = new Thickness(0, 4, 0, 0),
                });
            }

            return new Border
            {
                Background = Transparent,
                BorderBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0xDD, 0xDD, 0xDD)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 10),
                Child = stack,
            };
        }

        // ---- results: MHD single-card pager ---------------------------------------------------

        private void ShowPtResult(RoutePlan plan, WaypointChoice start, WaypointChoice dest)
        {
            FormRoot.Visibility = Visibility.Collapsed;
            ResultsRoot.Visibility = Visibility.Visible;
            ResultsSummaryText.Text = start.Name + " -> " + dest.Name;
            ResultsModeText.Text = Loc.S("Route_ModePublicTransport", "MHD");

            ResultsListPanel.Children.Clear();
            RouteAlternative alt = plan.Alternatives[0];
            List<RouteTransitLeg> items = alt.TransitItems ?? new List<RouteTransitLeg>();

            var pagerGrid = new Grid();
            pagerGrid.ColumnDefinitions.Add(new ColumnDefinition());
            pagerGrid.ColumnDefinitions.Add(new ColumnDefinition());
            var prevButton = new Button { Content = Loc.S("Route_PreviousConnection", "‹ Predchozi spojeni"), HorizontalAlignment = HorizontalAlignment.Stretch };
            var nextButton = new Button { Content = Loc.S("Route_NextConnection", "Dalsi spojeni ›"), HorizontalAlignment = HorizontalAlignment.Stretch };
            prevButton.Click += (s, e) => { SearchButton.IsEnabled = false; FetchPt(start, dest, _ptIndex - 1); };
            nextButton.Click += (s, e) => { SearchButton.IsEnabled = false; FetchPt(start, dest, _ptIndex + 1); };
            Grid.SetColumn(prevButton, 0);
            Grid.SetColumn(nextButton, 1);
            pagerGrid.Children.Add(prevButton);
            pagerGrid.Children.Add(nextButton);
            ResultsListPanel.Children.Add(pagerGrid);

            string span = items.Count > 0 ? FormatTime(items[0].DepartureIso) + " – " + FormatTime(items[items.Count - 1].ArrivalIso) : "";
            ResultsListPanel.Children.Add(new TextBlock { Text = span, FontSize = 22, FontWeight = FontWeights.Bold, Foreground = DarkText, Margin = new Thickness(0, 12, 0, 8) });

            for (int i = 0; i < items.Count; i++)
            {
                RouteTransitLeg leg = items[i];
                bool isLast = i == items.Count - 1;
                if (leg.Kind == RouteLegKind.Ride)
                    ResultsListPanel.Children.Add(BuildTransitRow(leg));
                else if (leg.Kind == RouteLegKind.Walk)
                    ResultsListPanel.Children.Add(BuildWalkRow(leg, isLast
                        ? Loc.S("Route_ArriveAtDestinationIn", "do cile dorazite za")
                        : Loc.S("Route_WalkTo", "pesky k ") + (leg.EndStopName ?? Loc.S("Route_NextStop", "dalsi zastavce"))));
                // type == Transfer -> no row, already implied by two consecutive ride rows -
                // mapy.cz's own UI does not show them either, per the plan doc.
            }

            // Czech keeps the existing "prestup(u)" catch-all form deliberately - passing it for
            // all three forms leaves the Czech output byte-identical while still letting English
            // pick a real singular/plural.
            int transfers = CountTransfers(items);
            string summary = transfers + " "
                + Loc.Plural("Route_Transfer", transfers, "prestup(u)", "prestup(u)", "prestup(u)")
                + " · " + FormatDuration(alt.TotalTimeSeconds);
            double price = FirstPrice(alt);
            // The amount stays InvariantCulture-formatted (this app never switches numeric
            // formatting); only the currency WORD is localized - the fare is CZK either way, so
            // English says "CZK", it does not convert anything.
            if (price > 0) summary += " · " + price.ToString("N2", CultureInfo.InvariantCulture) + Loc.S("Route_CurrencyCzk", " Kc");
            ResultsListPanel.Children.Add(new TextBlock { Text = summary, FontSize = 14, Foreground = GrayText, Margin = new Thickness(0, 8, 0, 8) });

            var goButton = new Button { Content = Loc.S("Route_GoButton", "Jet touto trasou"), HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 17 };
            goButton.Click += (s, e) => SelectAndGo(plan, 0, 200);
            ResultsListPanel.Children.Add(goButton);
        }

        private static Grid BuildTransitRow(RouteTransitLeg leg)
        {
            var grid = new Grid { Margin = new Thickness(0, 6, 0, 6) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var badge = new TextBlock
            {
                Text = VehicleBadge(leg.VehicleKind) + " " + (leg.RouteName ?? ""),
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(badge, 0);

            var stopsStack = new StackPanel { Margin = new Thickness(10, 0, 10, 0) };
            stopsStack.Children.Add(new TextBlock { Text = leg.StartStopName ?? "", FontSize = 14, TextWrapping = TextWrapping.Wrap });
            stopsStack.Children.Add(new TextBlock { Text = leg.EndStopName ?? "", FontSize = 14, TextWrapping = TextWrapping.Wrap });
            // "smer ..." is tripData[-1].stopName, NOT EndStopName - see the format doc's
            // "Boarding side" section for why the two are frequently different real destinations.
            if (!string.IsNullOrEmpty(leg.Headsign))
                stopsStack.Children.Add(new TextBlock { Text = Loc.S("Route_Headsign", "smer ") + leg.Headsign, FontSize = 12, Foreground = GrayText, TextWrapping = TextWrapping.Wrap });
            // Stand letter (tripData[boardingStop].stCodes[id==42]) takes priority over
            // startPlatform (trains/single bus only) - see the same section for why they are
            // NOT interchangeable and why stCodes[id==7]'s near-constant 'P' is excluded.
            string stand = !string.IsNullOrEmpty(leg.BoardingStand) ? Loc.S("Route_Stand", "stanoviste ") + leg.BoardingStand
                          : !string.IsNullOrEmpty(leg.StartPlatform) ? leg.StartPlatform : null;
            if (stand != null)
                stopsStack.Children.Add(new TextBlock { Text = stand, FontSize = 12, Foreground = GrayText });
            Grid.SetColumn(stopsStack, 1);

            var timesStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right };
            timesStack.Children.Add(new TextBlock { Text = FormatTime(leg.DepartureIso), FontSize = 14, HorizontalAlignment = HorizontalAlignment.Right });
            timesStack.Children.Add(new TextBlock { Text = FormatTime(leg.ArrivalIso), FontSize = 14, HorizontalAlignment = HorizontalAlignment.Right });
            Grid.SetColumn(timesStack, 2);

            grid.Children.Add(badge);
            grid.Children.Add(stopsStack);
            grid.Children.Add(timesStack);
            return grid;
        }

        private static Grid BuildWalkRow(RouteTransitLeg leg, string label)
        {
            var grid = new Grid { Margin = new Thickness(0, 6, 0, 6) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new TextBlock { Text = "\U0001F6B6", FontSize = 15, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(icon, 0);
            var text = new TextBlock { Text = label, FontSize = 14, Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(text, 1);
            var mins = new TextBlock { Text = MinutesBetween(leg.DepartureIso, leg.ArrivalIso) + " min", FontSize = 14, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(mins, 2);

            grid.Children.Add(icon);
            grid.Children.Add(text);
            grid.Children.Add(mins);
            return grid;
        }

        private void SelectAndGo(RoutePlan plan, int alternativeIndex, int criterion)
        {
            PendingRoutePlan.Set(plan, alternativeIndex, criterion);
            while (Frame.CanGoBack) Frame.GoBack();
        }

        private void EditButton_Click(object sender, RoutedEventArgs e)
        {
            ResultsRoot.Visibility = Visibility.Collapsed;
            FormRoot.Visibility = Visibility.Visible;
            FormStatusText.Text = "";
        }

        // ---- small formatting helpers ----------------------------------------------------------

        private static string VehicleBadge(RouteVehicleKind kind)
        {
            switch (kind)
            {
                case RouteVehicleKind.Bus: return "\U0001F68C";
                case RouteVehicleKind.Tram: return "\U0001F68B";
                case RouteVehicleKind.Metro: return "Ⓜ";
                case RouteVehicleKind.Train: return "\U0001F686";
                default: return "•"; // Unknown - a neutral badge, not an empty gap, per the plan
            }
        }

        private static string FormatDuration(double seconds)
        {
            int minutes = (int)Math.Round(seconds / 60.0);
            if (minutes < 60) return minutes + " min";
            return (minutes / 60) + " h " + (minutes % 60) + " min";
        }

        private static string FormatDistance(double meters)
        {
            if (meters < 1000) return ((int)Math.Round(meters)) + " m";
            return (meters / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " km";
        }

        private static string FormatTime(string iso)
        {
            DateTime dt;
            return DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt)
                ? dt.ToString("HH:mm", CultureInfo.InvariantCulture) : "";
        }

        private static int MinutesBetween(string startIso, string endIso)
        {
            DateTime a, b;
            if (DateTime.TryParse(startIso, CultureInfo.InvariantCulture, DateTimeStyles.None, out a) &&
                DateTime.TryParse(endIso, CultureInfo.InvariantCulture, DateTimeStyles.None, out b))
                return Math.Max(0, (int)Math.Round((b - a).TotalMinutes));
            return 0;
        }

        private static int CountTransfers(List<RouteTransitLeg> items)
        {
            int rides = 0;
            foreach (RouteTransitLeg it in items) if (it.Kind == RouteLegKind.Ride) rides++;
            return Math.Max(0, rides - 1);
        }

        private static double FirstPrice(RouteAlternative alt)
        {
            foreach (RoutePayment p in alt.Payments) if (p.Kind == "price") return p.Price;
            return alt.Payments.Count > 0 ? alt.Payments[0].Price : 0;
        }

        /// <summary>Matched by FAMILY, not equality: Modes carries one entry per mode tab (walk is
        /// 132), but _criterion can now also be 131, which would otherwise fall through and blank
        /// the results subtitle entirely. The walk variant is then named explicitly, since "on
        /// foot" alone no longer says which of the two routes is on screen.</summary>
        private static string ModeLabel(int criterion)
        {
            foreach (var m in Modes)
            {
                if (!SameModeFamily(m.Criterion, criterion)) continue;
                string label = m.Icon + " " + m.Label;
                if (IsWalk(criterion))
                    label += " · " + (criterion == WalkTouristCriterion
                        ? Loc.S("Route_WalkTourist", "turistická")
                        : Loc.S("Route_WalkFast", "nejrychlejší"));
                return label;
            }
            return "";
        }
    }
}
