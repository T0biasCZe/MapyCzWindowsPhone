using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Documents;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;
using MapRender.Poi;
using MapyCzWpClientRT.Modules.Poi;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Pages
{
    /// <summary>TRANSIT-UI-PLAN.md Screen 3 - see this page's own XAML comment for the overall
    /// shape. State here tracks "what's currently on screen" (_currentLineId/_currentDirection/
    /// _currentInterval) separately from ConnectionNavigationArgs (what we were launched with),
    /// since the line selector and direction flip both change what's displayed without a new
    /// navigation.</summary>
    public sealed partial class ConnectionPage : Page
    {
        private static readonly SolidColorBrush AccentRed = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23));
        private static readonly SolidColorBrush AccentGreen = new SolidColorBrush(Color.FromArgb(255, 0x4D, 0xA6, 0x21));
        private static readonly SolidColorBrush DarkText = new SolidColorBrush(Color.FromArgb(255, 0x20, 0x20, 0x20));

        private ConnectionNavigationArgs _args;
        private PoiTimetable _timetable;
        private PoiTimetableInterval _currentInterval;
        private string _currentLineId;
        private int _currentDirection;
        private bool _stopsExpanded;
        private bool _departuresExpanded = true;
        /// <summary>False for a line that only ever runs one direction from this sign (a single-
        /// pole/terminus station, e.g. a tram/bus depot stop) - the ⇄ swap only makes sense when
        /// the line actually HAS a second direction to flip to.</summary>
        private bool _directionFlipEnabled = true;

        private readonly Dictionary<PoiTransportLine, Border> _lineTabBorders = new Dictionary<PoiTransportLine, Border>();
        private readonly Dictionary<PoiTimetableInterval, Border> _intervalTabBorders = new Dictionary<PoiTimetableInterval, Border>();
        private readonly Dictionary<PoiTimetableDayType, Border> _dayTypeTabBorders = new Dictionary<PoiTimetableDayType, Border>();

        public ConnectionPage()
        {
            InitializeComponent();

            // The static chrome only. Line/interval/day-type tab labels and the stop list all
            // come from the server and stay in its language - that's axis 3 of
            // br4-research/PHONE-LOCALIZATION-PLAN.md, deliberately deferred.
            Loc.ApplyText(StatusText, "Common_Loading");
            Loc.ApplyText(StopsHeaderText, "Connection_StopsHeader");
            Loc.ApplyText(DeparturesHeaderText, "Connection_DeparturesHeader");
            Loc.ApplyContent(ShowStopsButton, "Connection_ShowStops");
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            _args = e.Parameter as ConnectionNavigationArgs;
            if (_args == null || _args.Lines == null || _args.Lines.Count == 0)
            {
                StatusText.Text = Loc.S("Connection_CannotLoad", "Nelze načíst jízdní řád.");
                return;
            }

            HeaderBand.Title = _args.StationTitle;
            BuildLineTabs(_args.Lines);

            PoiTransportLine initialLine = null;
            foreach (PoiTransportLine line in _args.Lines)
            {
                if (string.Equals(line.Id, _args.InitialLineId, StringComparison.Ordinal)) { initialLine = line; break; }
            }
            if (initialLine == null) initialLine = _args.Lines[0];

            SelectLine(initialLine, _args.InitialDirection);
        }

        private void SelectLine(PoiTransportLine line, int direction)
        {
            UpdateLineTabSelection(line);
            _currentLineId = line.Id;
            _currentDirection = direction;

            PoiTransportLine ignoredLine;
            int ignoredDirection;
            _directionFlipEnabled = TryFindOppositeDirection(line, direction, out ignoredLine, out ignoredDirection);
            DirectionSwapIcon.Visibility = _directionFlipEnabled ? Visibility.Visible : Visibility.Collapsed;

            var ignored = LoadTimetableAsync(_args.SignId, line.Id, direction);
        }

        /// <summary>Finds "the other direction" of the route currently on screen - two shapes
        /// confirmed on real devices: a bus/tram line usually carries BOTH directions as two
        /// departures[] entries on the SAME PoiTransportLine (checked first), but a train/S-line
        /// station instead lists the same route number (e.g. "S1") as two entirely SEPARATE
        /// PoiTransportLine entries in ConnectionNavigationArgs.Lines, one per direction (user-
        /// confirmed: "S1 Opava Východ -> Český Těšín" and "S1 Český Těšín -> Opava Východ" show
        /// as two distinct lines, not one with two departures) - falls back to a sibling entry
        /// with a matching Title for that case. Returns false (nothing to flip to) only when
        /// neither shape finds a second direction - e.g. a genuine terminus/depot stop.</summary>
        private bool TryFindOppositeDirection(PoiTransportLine line, int direction, out PoiTransportLine oppositeLine, out int oppositeDirection)
        {
            foreach (PoiTransportDeparture departure in line.Departures)
            {
                if (departure.Direction != direction)
                {
                    oppositeLine = line;
                    oppositeDirection = departure.Direction;
                    return true;
                }
            }

            if (_args != null && _args.Lines != null && !string.IsNullOrEmpty(line.Title))
            {
                foreach (PoiTransportLine sibling in _args.Lines)
                {
                    if (sibling == line) continue;
                    if (!string.Equals(sibling.Title, line.Title, StringComparison.Ordinal)) continue;
                    if (sibling.Departures.Count == 0) continue;

                    oppositeLine = sibling;
                    oppositeDirection = sibling.Departures[0].Direction;
                    return true;
                }
            }

            oppositeLine = null;
            oppositeDirection = 0;
            return false;
        }

        /// <summary>Same Task.Run + apply-on-UI-thread pattern PlacePage.LoadDetailAsync already
        /// uses (a Page isn't bound by PHONE-APP-PLAN's IBackgroundRunner threading rule).
        /// Guards against a stale response landing after the user already picked a different
        /// line/direction again - SelectLine updates _currentLineId/_currentDirection BEFORE
        /// starting the fetch, so a mismatch here means a newer request is already in flight.</summary>
        private async Task LoadTimetableAsync(long signId, string lineId, int direction)
        {
            StatusText.Text = Loc.S("Common_Loading", "Načítání…");
            StatusText.Visibility = Visibility.Visible;

            PoiTimetable timetable = null;
            await Task.Run(() =>
            {
                byte[] request = PoiTimetableProtocol.BuildSheetIntervalsCall(signId, lineId, direction);
                byte[] response = MapyHttpClient.PostFrpc(PoiTimetableProtocol.DefaultEndpoint, request);
                if (response != null)
                {
                    try { timetable = PoiTimetableProtocol.ParseSheetIntervalsResponse(response); }
                    catch { timetable = null; } // malformed/unexpected shape - graceful miss
                }
            });

            if (!string.Equals(lineId, _currentLineId, StringComparison.Ordinal) || direction != _currentDirection)
                return; // superseded by a newer selection while this was in flight

            _timetable = timetable;
            if (timetable == null || timetable.Intervals.Count == 0)
            {
                StatusText.Text = Loc.S("Connection_LoadFailed", "Nepodařilo se načíst jízdní řád.");
                return;
            }

            StatusText.Visibility = Visibility.Collapsed;
            ApplyTimetable(timetable);
        }

        private void ApplyTimetable(PoiTimetable timetable)
        {
            PoiTransportDeparture matching = FindDeparture(_args.Lines, _currentLineId, _currentDirection);
            DirectionText.Text = matching != null && !string.IsNullOrEmpty(matching.Terminus)
                ? "→ " + matching.Terminus : "";

            if (timetable.Intervals.Count > 1)
            {
                ValidityText.Visibility = Visibility.Collapsed;
                IntervalTabsScroller.Visibility = Visibility.Visible;
                BuildIntervalTabs(timetable.Intervals);
                SetTabSelected(_intervalTabBorders[timetable.Intervals[0]], true);
                ApplyInterval(timetable.Intervals[0]);
            }
            else
            {
                IntervalTabsScroller.Visibility = Visibility.Collapsed;
                ValidityText.Text = Loc.S("Connection_ValidUntil", "Platnost do ") + FormatDateShort(timetable.Intervals[0].ValidToIso);
                ValidityText.Visibility = Visibility.Visible;
                ApplyInterval(timetable.Intervals[0]);
            }
        }

        private static PoiTransportDeparture FindDeparture(List<PoiTransportLine> lines, string lineId, int direction)
        {
            foreach (PoiTransportLine line in lines)
            {
                if (!string.Equals(line.Id, lineId, StringComparison.Ordinal)) continue;
                foreach (PoiTransportDeparture departure in line.Departures)
                {
                    if (departure.Direction == direction) return departure;
                }
            }
            return null;
        }

        // ---- Line selector --------------------------------------------------------------

        private void BuildLineTabs(List<PoiTransportLine> lines)
        {
            LineSelectorPanel.Children.Clear();
            _lineTabBorders.Clear();
            foreach (PoiTransportLine line in lines)
            {
                Border border = BuildLineTab(line);
                LineSelectorPanel.Children.Add(border);
                _lineTabBorders[line] = border;
            }
        }

        /// <summary>Two INDEPENDENT visual states, exactly as the reference screenshots showed:
        /// selected = an outline box (BorderThickness toggled in UpdateLineTabSelection), night
        /// = a filled green background (fixed for the line's whole lifetime on this page, set
        /// once here) - a line can be both, or either, or neither.</summary>
        private Border BuildLineTab(PoiTransportLine line)
        {
            var text = new TextBlock
            {
                Text = line.Title,
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = line.Night ? new SolidColorBrush(Colors.White) : DarkText,
            };
            var border = new Border
            {
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 6, 0),
                CornerRadius = new CornerRadius(4),
                Background = line.Night ? AccentGreen : new SolidColorBrush(Colors.Transparent),
                BorderBrush = DarkText,
                BorderThickness = new Thickness(0),
                Tag = line,
                Child = text,
            };
            border.Tapped += LineTab_Tapped;
            return border;
        }

        private void LineTab_Tapped(object sender, TappedRoutedEventArgs e)
        {
            var line = ((FrameworkElement)sender).Tag as PoiTransportLine;
            if (line == null) return;
            int direction = line.Departures.Count > 0 ? line.Departures[0].Direction : 1;
            SelectLine(line, direction);
        }

        private void UpdateLineTabSelection(PoiTransportLine selected)
        {
            foreach (KeyValuePair<PoiTransportLine, Border> kv in _lineTabBorders)
                kv.Value.BorderThickness = new Thickness(kv.Key == selected ? 2 : 0);
        }

        // ---- Direction flip ---------------------------------------------------------------

        private void DirectionPanel_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (!_directionFlipEnabled) return;
            if (_args == null || string.IsNullOrEmpty(_currentLineId)) return;
            PoiTransportLine current = null;
            foreach (PoiTransportLine line in _args.Lines)
            {
                if (string.Equals(line.Id, _currentLineId, StringComparison.Ordinal)) { current = line; break; }
            }
            if (current == null) return;

            // Same-line reversed departure (bus/tram) or a sibling PoiTransportLine entry
            // (train/S-line) - see TryFindOppositeDirection's own doc comment. SelectLine
            // switches the line-tab selection too when it lands on a sibling entry.
            PoiTransportLine oppositeLine;
            int oppositeDirection;
            if (TryFindOppositeDirection(current, _currentDirection, out oppositeLine, out oppositeDirection))
                SelectLine(oppositeLine, oppositeDirection);
        }

        // ---- Validity / interval picker ----------------------------------------------------

        private void BuildIntervalTabs(List<PoiTimetableInterval> intervals)
        {
            IntervalTabsPanel.Children.Clear();
            _intervalTabBorders.Clear();
            foreach (PoiTimetableInterval interval in intervals)
            {
                string label = Loc.S("Connection_UntilShort", "do ") + FormatDateShort(interval.ValidToIso);
                Border border = AddTabButton(IntervalTabsPanel, label, false);
                border.Tag = interval;
                border.Tapped += IntervalTab_Tapped;
                _intervalTabBorders[interval] = border;
            }
        }

        private void IntervalTab_Tapped(object sender, TappedRoutedEventArgs e)
        {
            var interval = ((FrameworkElement)sender).Tag as PoiTimetableInterval;
            if (interval == null) return;
            foreach (KeyValuePair<PoiTimetableInterval, Border> kv in _intervalTabBorders)
                SetTabSelected(kv.Value, kv.Key == interval);
            ApplyInterval(interval);
        }

        /// <summary>"2026-10-31T01:00:00+01:00" -> "31. 10." (Czech) or "31/10" (English) - just
        /// the date portion, no time/timezone math needed for a display-only validity line.
        ///
        /// The day/month ORDER is the same in both, so only the separators are localized - which
        /// is why this stays a format string rather than a DateTime.ToString with a culture. The
        /// two numbers themselves stay InvariantCulture, like every other number in this app.</summary>
        private static string FormatDateShort(string iso)
        {
            if (string.IsNullOrEmpty(iso)) return "";
            int tIndex = iso.IndexOf('T');
            string datePart = tIndex >= 0 ? iso.Substring(0, tIndex) : iso;
            string[] parts = datePart.Split('-');
            if (parts.Length != 3) return "";
            int month, day;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out month)) return "";
            if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out day)) return "";
            return string.Format(CultureInfo.InvariantCulture, Loc.S("Connection_DateShort", "{0}. {1}."), day, month);
        }

        // ---- ZASTÁVKY NA TRASE / ODJEZDY collapse toggles ------------------------------------

        private void StopsHeader_Tapped(object sender, TappedRoutedEventArgs e)
        {
            _stopsExpanded = !_stopsExpanded;
            StopsPanel.Visibility = _stopsExpanded ? Visibility.Visible : Visibility.Collapsed;
            StopsHeaderArrow.Text = _stopsExpanded ? "▾" : "▸";
        }

        private void DeparturesHeader_Tapped(object sender, TappedRoutedEventArgs e)
        {
            _departuresExpanded = !_departuresExpanded;
            DeparturesPanel.Visibility = _departuresExpanded ? Visibility.Visible : Visibility.Collapsed;
            DeparturesHeaderArrow.Text = _departuresExpanded ? "▾" : "▸";
        }

        // ---- One interval's content: stop list + day-type tabs + hours + legend -------------

        private void ApplyInterval(PoiTimetableInterval interval)
        {
            _currentInterval = interval;

            BuildStopsPanel(interval);

            DayTypeTabsPanel.Children.Clear();
            _dayTypeTabBorders.Clear();
            PoiTimetableDayType defaultDayType = null;
            foreach (PoiTimetableDayType dayType in interval.TimeTables)
            {
                Border border = AddTabButton(DayTypeTabsPanel, dayType.Title, dayType.Active);
                border.Tag = dayType;
                border.Tapped += DayTypeTab_Tapped;
                _dayTypeTabBorders[dayType] = border;
                if (dayType.Active) defaultDayType = dayType;
            }
            if (defaultDayType == null && interval.TimeTables.Count > 0) defaultDayType = interval.TimeTables[0];

            if (defaultDayType != null) SelectDayType(defaultDayType);
            else { HoursPanel.Children.Clear(); LegendPanel.Children.Clear(); AgenciesText.Visibility = Visibility.Collapsed; }
        }

        private void BuildStopsPanel(PoiTimetableInterval interval)
        {
            StopsPanel.Children.Clear();
            bool beforeCurrent = true; // stops ahead of isStart in the array are already passed
            foreach (PoiTimetableStop stop in interval.StopList)
            {
                if (stop.IsStart) beforeCurrent = false;

                Brush foreground;
                FontWeight weight = FontWeights.Normal;
                if (stop.IsStart) { foreground = AccentRed; weight = FontWeights.Bold; }
                else if (beforeCurrent) foreground = new SolidColorBrush(Colors.Gray);
                else foreground = DarkText;

                string label = (stop.IsStart ? "● " : "    ") + (stop.Title ?? "");
                if (stop.HasTimeRun) label += "   +" + stop.TimeRunMinutes.ToString(CultureInfo.InvariantCulture);

                StopsPanel.Children.Add(new TextBlock
                {
                    Text = label,
                    FontSize = 15,
                    FontWeight = weight,
                    Foreground = foreground,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 6),
                });
            }
        }

        private void DayTypeTab_Tapped(object sender, TappedRoutedEventArgs e)
        {
            var dayType = ((FrameworkElement)sender).Tag as PoiTimetableDayType;
            if (dayType != null) SelectDayType(dayType);
        }

        private void SelectDayType(PoiTimetableDayType dayType)
        {
            foreach (KeyValuePair<PoiTimetableDayType, Border> kv in _dayTypeTabBorders)
                SetTabSelected(kv.Value, kv.Key == dayType);

            BuildHoursPanel(dayType);
            BuildLegend(dayType);
        }

        /// <summary>Only highlights a "next departure" when this day-type is the server's own
        /// active:true tab - manually switching to e.g. "Sobota" on a Wednesday makes "next
        /// departure" meaningless (TRANSIT-UI-PLAN.md's own guard).</summary>
        private void BuildHoursPanel(PoiTimetableDayType dayType)
        {
            HoursPanel.Children.Clear();

            int highlightHourIndex = -1, highlightMinute = -1;
            if (dayType.Active) FindNextDeparture(dayType, out highlightHourIndex, out highlightMinute);

            for (int i = 0; i < dayType.Hours.Count; i++)
            {
                bool isHighlighted = i == highlightHourIndex;
                UIElement row = AddHourRow(dayType.Hours[i], isHighlighted ? highlightMinute : -1);
                if (isHighlighted)
                {
                    HoursPanel.Children.Add(new Border
                    {
                        Background = new SolidColorBrush(Color.FromArgb(40, 0x4D, 0xA6, 0x21)),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(6, 4, 6, 4),
                        Margin = new Thickness(0, 0, 0, 2),
                        Child = row,
                    });
                }
                else
                {
                    HoursPanel.Children.Add(row);
                }
            }
        }

        /// <summary>One hour = ONE wrapping TextBlock with inline Runs for the minute + its
        /// superscript-letter exceptions, not one element per minute - a single day-type can
        /// hold ~20 hours x ~20 departures, and a TextBlock per minute would land squarely in
        /// the "wrong primitive at this volume" trap LabelModule already hit at ~4700 elements/
        /// 800ms rebuilds (see TRANSIT-UI-PLAN.md's own "Rendering note that matters").</summary>
        private static TextBlock AddHourRow(PoiTimetableHour hour, int highlightMinuteValue)
        {
            var block = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 16, Foreground = DarkText };

            block.Inlines.Add(new Run
            {
                Text = hour.Hour.ToString(CultureInfo.InvariantCulture).PadLeft(2) + " │ ",
                FontWeight = FontWeights.Bold,
            });

            foreach (PoiTimetableMinute minute in hour.Minutes)
            {
                bool isNext = minute.Minute == highlightMinuteValue;
                block.Inlines.Add(new Run
                {
                    Text = minute.Minute.ToString("00", CultureInfo.InvariantCulture),
                    FontWeight = isNext ? FontWeights.Bold : FontWeights.Normal,
                });

                foreach (PoiTimetableDepartureExc exc in minute.Exceptions)
                {
                    block.Inlines.Add(new Run { Text = exc.Letter, FontSize = 11 });
                }

                block.Inlines.Add(new Run { Text = "  " });
            }

            return block;
        }

        /// <summary>hours[] is service-day ordered, NOT clock-sorted (a night line can run
        /// 22,23,0,1,2,3) - walk the array by INDEX from the current hour forward, never a
        /// numeric hour>=now comparison. See PoiTimetableHour's own doc comment and
        /// TRANSIT-UI-PLAN.md's "Next-departure highlight" section for the full reasoning.</summary>
        private static void FindNextDeparture(PoiTimetableDayType dayType, out int hourIndex, out int minuteValue)
        {
            hourIndex = -1;
            minuteValue = -1;

            DateTime now = DateTime.Now;
            int startIndex = -1;
            for (int i = 0; i < dayType.Hours.Count; i++)
            {
                if (dayType.Hours[i].Hour == now.Hour) { startIndex = i; break; }
            }
            if (startIndex < 0) return; // this line isn't running at this hour - no highlight

            foreach (PoiTimetableMinute minute in dayType.Hours[startIndex].Minutes)
            {
                if (minute.Minute >= now.Minute)
                {
                    hourIndex = startIndex;
                    minuteValue = minute.Minute;
                    return;
                }
            }

            for (int i = startIndex + 1; i < dayType.Hours.Count; i++)
            {
                if (dayType.Hours[i].Minutes.Count > 0)
                {
                    hourIndex = i;
                    minuteValue = dayType.Hours[i].Minutes[0].Minute;
                    return;
                }
            }
            // Array ran out without finding a later departure - no highlight.
        }

        private void BuildLegend(PoiTimetableDayType dayType)
        {
            LegendPanel.Children.Clear();

            if (_currentInterval != null)
            {
                foreach (PoiTimetableExceptionEntry exc in _currentInterval.ExceptionList)
                {
                    LegendPanel.Children.Add(new TextBlock
                    {
                        Text = exc.Letter + " – " + exc.Text,
                        FontSize = 13,
                        Foreground = new SolidColorBrush(Colors.Gray),
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 0, 0, 2),
                    });
                }
            }

            foreach (string exc in dayType.TimeTableExc)
            {
                LegendPanel.Children.Add(new TextBlock
                {
                    Text = exc,
                    FontSize = 13,
                    Foreground = new SolidColorBrush(Colors.Gray),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 2),
                });
            }

            var agencyNames = new List<string>();
            if (_timetable != null)
            {
                foreach (PoiTimetableAgency agency in _timetable.Agencies)
                {
                    if (!string.IsNullOrEmpty(agency.Name)) agencyNames.Add(agency.Name);
                }
            }
            if (agencyNames.Count > 0)
            {
                AgenciesText.Text = Loc.S("Connection_Operator", "Dopravce: ") + string.Join(", ", agencyNames);
                AgenciesText.Visibility = Visibility.Visible;
            }
            else
            {
                AgenciesText.Visibility = Visibility.Collapsed;
            }
        }

        // ---- Small shared tab-strip helpers (line/interval/day-type all use this look) ------

        private static Border AddTabButton(StackPanel panel, string label, bool selected)
        {
            var text = new TextBlock { Text = label, FontSize = 16, FontWeight = FontWeights.SemiBold };
            var border = new Border
            {
                Padding = new Thickness(14, 6, 14, 6),
                Margin = new Thickness(0, 0, 8, 0),
                CornerRadius = new CornerRadius(16),
                BorderBrush = AccentRed,
                BorderThickness = new Thickness(2),
                Child = text,
            };
            SetTabSelected(border, selected);
            panel.Children.Add(border);
            return border;
        }

        private static void SetTabSelected(Border border, bool selected)
        {
            border.Background = selected ? AccentRed : new SolidColorBrush(Colors.Transparent);
            var text = border.Child as TextBlock;
            if (text != null) text.Foreground = selected ? new SolidColorBrush(Colors.White) : DarkText;
        }

        /// <summary>Same StopSignsClient resolution PlacePage's own button uses, but with THIS
        /// sign highlighted (TRANSIT-UI-PLAN.md's own Screen 3 mockup: "→ StopMapPage, THIS sign
        /// highlighted") - _args.Signs is the whole station's sign list PlacePage already had
        /// from its own detail() fetch, carried through ConnectionNavigationArgs so this page
        /// needs no new detail() call of its own either.</summary>
        private async void ShowStopsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_args == null || _args.Signs == null || _args.Signs.Count == 0) return;

            ShowStopsButton.IsEnabled = false;
            List<PoiSign> signsSnapshot = _args.Signs;
            List<StopSignEntry> resolved = null;
            await Task.Run(() => resolved = StopSignsClient.ResolveDesignations(signsSnapshot));
            ShowStopsButton.IsEnabled = true;

            if (resolved == null || resolved.Count == 0) return;

            var navArgs = new StopMapNavigationArgs { StationTitle = HeaderBand.Title, Signs = resolved, HighlightSignId = _args.SignId };
            (Windows.UI.Xaml.Window.Current.Content as Frame)?.Navigate(typeof(StopMapPage), navArgs);
        }
    }
}
