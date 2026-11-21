using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Windows.System;
using Windows.UI.Core;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Text;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;
using MapRender.Backpack;
using MapRender.Poi;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Modules.Poi;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Pages
{
    public sealed partial class PlacePage : Page
    {
        private PlaceNavigationArgs _args;
        private PoiDetail _detail;

        // ---- Baťůžek (2026-09-13) ----------------------------------------------------------
        /// <summary>Guards the backpack button against a double-tap firing two overlapping
        /// AddFavorite/RemoveFavorite background writes for the same place.</summary>
        private bool _starBusy;
        private bool _isFavorite;
        private readonly AppBarButton _backpackButton;
        private readonly AppBarButton _reviewButton;

        /// <summary>Opens the review editor (stars, text, photos) for this place; hidden until the detail has loaded.</summary>
        private void ReviewButton_Click(object sender, RoutedEventArgs e)
        {
            if (_args == null) return;
            if (!MapyCzWpClientRT.Core.SharingService.SignedIn)
            {
                var ignoredMsg = new Windows.UI.Popups.MessageDialog(Loc.S("Review_SignIn", "Pro psaní hodnocení se přihlaste účtem Seznam v Nastavení > Účet."), Loc.S("Place_RateButton", "Ohodnotit")).ShowAsync();
                return;
            }
            var navArgs = new ReviewEditArgs { Source = _args.Source, PoiId = _args.PoiId, Title = _args.Title };
            var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => Frame.Navigate(typeof(ReviewEditPage), navArgs));
        }

        // Transit (Source == "pubt") state - see ApplyTransitDetail/SelectTransitGroup.
        private long _transitSignId;
        private readonly Dictionary<PoiTransportLineGroup, Border> _modeTabBorders = new Dictionary<PoiTransportLineGroup, Border>();
        private PoiTransportLineGroup _currentTransitGroup;
        /// <summary>sign id -> resolved designation ("H1", "4") - null until
        /// LoadSignDesignationsAsync's lazy fetch (kicked off right after the rows first render,
        /// see ApplyTransitDetail) resolves; SelectTransitGroup rebuilds the rows once it does,
        /// exactly the same "render now, fill in once the network answers" pattern
        /// PoiReviewsClient's own follow-up fetch already uses in LoadDetailAsync below.</summary>
        private Dictionary<long, string> _signDesignations;

        public PlacePage()
        {
            InitializeComponent();

            // Static chrome only - the place's own title, facts, opening captions and transit
            // line/terminus names all come from the server and stay in its language (axis 3 of
            // br4-research/PHONE-LOCALIZATION-PLAN.md, deferred).
            Loc.ApplyText(StatusText, "Common_Loading");
            Loc.ApplyContent(ShowStopsButton, "Connection_ShowStops");
            Loc.ApplyText(FromThisStopHeader, "Place_FromThisStop");
            Loc.ApplyText(FromOtherStopsHeader, "Place_FromOtherStops");
            // AppBarButton.Label is a plain string property, not ContentControl.Content - and
            // Loc.S already hands back the Czech default when the UI isn't English, so the
            // assignment is self-guarding.
            RouteButton.Label = Loc.S("Place_RouteButton", "Trasa");

            // Baťůžek toggle - a bottom-bar icon button now, NOT a star next to the title (the
            // user's own correction, 2026-09-13: "I don't like the Star being next to the name...
            // it should instead be rendered as a button on the bottom bar"). Real PNG icons
            // (Assets/icons/BackpackAdd.png / BackpackRemove.png), matching the two states, rather
            // than a ★/☆ glyph swap - the user supplied these specifically for this. Collapsed
            // until a real detail response lands, same reasoning as the old star (starring before
            // then would save the "(bez názvu)"/loading placeholder as the title) - see
            // EnableBackpackActions below.
            // Review button; shown together with the backpack button once the place is loaded.
            _reviewButton = new AppBarButton { Label = Loc.S("Place_RateButton", "Ohodnotit"), Icon = new SymbolIcon(Symbol.Edit), Visibility = Visibility.Collapsed };
            _reviewButton.Click += ReviewButton_Click;
            PlaceAppBar.PrimaryCommands.Add(_reviewButton);
            _backpackButton = new AppBarButton { Visibility = Visibility.Collapsed };
            _backpackButton.Click += BackpackButton_Click;
            PlaceAppBar.PrimaryCommands.Add(_backpackButton);
        }

        /// <summary>e.Parameter is whatever MapView's TryNavigate passed to Frame.Navigate -
        /// PlaceNavigationArgs when reached from a POI tap, per this page's own doc comment.
        /// Title (and the route button) come up immediately from that; everything else waits on
        /// LoadDetailAsync's own network round trip.</summary>
        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            _args = e.Parameter as PlaceNavigationArgs;
            HeaderBand.Title = _args != null && !string.IsNullOrEmpty(_args.Title) ? _args.Title : Loc.S("Common_Unnamed", "(bez názvu)");

            if (_args != null && _args.PoiId != 0 && !string.IsNullOrEmpty(_args.Source))
            {
                var ignored = LoadDetailAsync(_args.Source, _args.PoiId);
            }
            else
            {
                // Missing identifier - can't build a detail request at all. Graceful, not a
                // crash: the page still shows its title, just nothing below it.
                StatusText.Text = Loc.S("Place_CannotLoad", "Nelze načíst podrobnosti o místě.");
            }
        }

        /// <summary>Background fetch + parse (Task.Run, same pattern SettingsPage's own cache-
        /// stats/clear code already uses for a Page - unlike IMapModule bodies, a Page isn't
        /// bound by PHONE-APP-PLAN's IBackgroundRunner threading rule), then applies the result
        /// on the UI thread. A second, independent fetch for individual reviews follows once the
        /// detail response confirms there's anything to show - see PoiReviewsClient's own doc
        /// comment for why that can't come from the detail response itself.</summary>
        private async Task LoadDetailAsync(string source, long id)
        {
            PoiDetail detail = null;
            bool isFavorite = false;
            await Task.Run(() =>
            {
                byte[] request = PoiDetailProtocol.BuildDetailCall(source, id);
                byte[] response = MapyHttpClient.PostFrpc(PoiAggProtocol.DefaultEndpoint, request);
                if (response != null)
                {
                    try { detail = PoiDetailProtocol.ParseDetailResponse(response); }
                    catch { detail = null; } // malformed/unexpected shape - graceful miss
                }
                // BackpackStore blocks on real file I/O (see its own doc comment) - done here,
                // off the UI thread, alongside the network fetch rather than in ApplyDetail.
                if (detail != null) isFavorite = BackpackStore.IsFavorite(source, id);
            });

            _detail = detail;
            if (detail == null)
            {
                StatusText.Text = Loc.S("Place_LoadFailed", "Nepodařilo se načíst podrobnosti o místě.");
                return;
            }

            StatusText.Visibility = Visibility.Collapsed;
            // Opened from "My reviews" there is no map position yet - the route button needs one.
            if (_args != null && _args.Lat == 0 && _args.Lon == 0) { _args.Lat = detail.Lat; _args.Lon = detail.Lon; }
            EnableBackpackActions(isFavorite);
            ApplyDetail(detail);

            if (detail.HasReview && detail.ReviewTotal > 0)
            {
                var reviews = await Task.Run(() => PoiReviewsClient.FetchReviews(source, id, 7));
                ApplyReviews(reviews);
            }
        }

        private void ApplyDetail(PoiDetail detail)
        {
            // Transit stop - a completely different layout (TRANSIT-UI-PLAN.md Screen 1), not a
            // few extra fields bolted onto the normal one. Photo/address/description/opening/
            // facts/review are all skipped for a stop (review is present on the wire but inert -
            // PoiDetail.HasReview is already false for it, see that field's own doc comment) and
            // Phone/E-mail/Web never applies to one either - returning early here is what keeps
            // the normal per-field code below from running at all for Source == "pubt".
            if (string.Equals(detail.Source, "pubt", StringComparison.Ordinal))
            {
                ApplyTransitDetail(detail);
                return;
            }

            ApplyPreviewPhoto(detail);

            if (!string.IsNullOrEmpty(detail.AddressText))
            {
                AddressText.Text = detail.AddressText;
                AddressText.Visibility = Visibility.Visible;
            }

            if (!string.IsNullOrEmpty(detail.Description))
            {
                DescriptionText.Text = detail.Description;
                DescriptionText.Visibility = Visibility.Visible;
            }

            if (detail.HasOpening && !string.IsNullOrEmpty(detail.OpeningStateCaption))
            {
                OpeningStateText.Text = detail.OpeningStateCaption;
                // "Zavřeno" in the real captures reads as a warning; "Otevřeno" as fine - same
                // red/green convention the rest of this app's chrome already uses (AccentLine).
                OpeningStateText.Foreground = new SolidColorBrush(
                    string.Equals(detail.OpeningStateCaption, "Otevřeno", StringComparison.OrdinalIgnoreCase)
                        ? Color.FromArgb(255, 0x4D, 0xA6, 0x21)
                        : Color.FromArgb(255, 0xE8, 0x11, 0x23));

                if (!string.IsNullOrEmpty(detail.OpeningActualText))
                    OpeningActualDetailText.Text = detail.OpeningActualText;

                if (detail.OpeningWeek.Count > 0)
                {
                    // .NET's DayOfWeek is Sunday=0..Saturday=6; PoiOpeningDay.Weekday is ISO
                    // (Monday=1..Sunday=7) - convert once, then a plain equality check per row.
                    int todayIso = ((int)DateTime.Now.DayOfWeek + 6) % 7 + 1;

                    foreach (PoiOpeningDay day in detail.OpeningWeek)
                    {
                        bool isToday = day.Weekday == todayIso;
                        FontWeight weight = isToday ? FontWeights.Bold : FontWeights.Normal;

                        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                        var dayLabel = new TextBlock
                        {
                            Text = WeekdayAbbreviation(day.Weekday),
                            FontSize = 14,
                            FontWeight = weight,
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 0x20, 0x20, 0x20)),
                        };
                        Grid.SetColumn(dayLabel, 0);
                        row.Children.Add(dayLabel);

                        // Our own text for an empty row - unlike the "Otevřeno" comparison above,
                        // which tests a SERVER-supplied caption and must stay a Czech literal.
                        string hoursText = day.Closed || day.Intervals.Count == 0
                            ? Loc.S("Place_Closed", "Zavřeno") : string.Join(", ", day.Intervals);
                        var hoursLabel = new TextBlock
                        {
                            Text = hoursText,
                            FontSize = 14,
                            FontWeight = weight,
                            Foreground = new SolidColorBrush(day.Closed ? Colors.Gray : Color.FromArgb(255, 0x20, 0x20, 0x20)),
                            TextWrapping = TextWrapping.Wrap,
                        };
                        Grid.SetColumn(hoursLabel, 1);
                        row.Children.Add(hoursLabel);

                        OpeningHoursPanel.Children.Add(row);
                    }
                    OpeningHoursPanel.Visibility = Visibility.Visible;
                }

                OpeningPanel.Visibility = Visibility.Visible;
            }

            if (detail.Facts.Count > 0)
            {
                foreach (PoiFact fact in detail.Facts)
                {
                    bool hasLink = !string.IsNullOrEmpty(fact.Url);
                    var block = new TextBlock
                    {
                        Text = "• " + fact.Text,
                        FontSize = 16,
                        // Green for a linked fact (matches the reference screenshot's own link
                        // colour, same green this app's chrome already uses elsewhere), same as
                        // the rest of this app's website/phone/e-mail links open externally -
                        // see WebButton_Click's own doc comment for that precedent.
                        Foreground = new SolidColorBrush(hasLink
                            ? Color.FromArgb(255, 0x4D, 0xA6, 0x21)
                            : Color.FromArgb(255, 0x20, 0x20, 0x20)),
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 0, 0, 4),
                    };
                    if (hasLink)
                    {
                        string url = fact.Url;
                        block.Tapped += async (s, e) =>
                        {
                            try { await Launcher.LaunchUriAsync(new Uri(url)); }
                            catch { /* no browser / navigation declined - nothing more to do */ }
                        };
                    }
                    FactsPanel.Children.Add(block);
                }
                FactsPanel.Visibility = Visibility.Visible;
            }

            if (detail.HasReview)
            {
                ReviewsDivider.Visibility = Visibility.Visible;
                string caption = string.IsNullOrEmpty(detail.ReviewCaption) ? "" : detail.ReviewCaption + " · ";
                ReviewSummaryText.Text = caption + detail.ReviewStars.ToString("F1", CultureInfo.InvariantCulture) +
                    " ★ (" + detail.ReviewTotal + " " +
                    Loc.Plural("Place_Review", detail.ReviewTotal, "hodnocení", "hodnocení", "hodnocení") + ")";
                ReviewSummaryPanel.Visibility = Visibility.Visible;
            }

            // Phone/Email/Web only exist once the detail fetch confirms them - Trasa (route) is
            // already in XAML since it never needed to wait on this (see RouteButton's own
            // comment in PlacePage.xaml).
            if (detail.HasPhone)
            {
                string number = (detail.PhoneCountryCode ?? "") + detail.PhoneNumber;
                var button = new AppBarButton { Label = Loc.S("Place_Call", "Volat"), Tag = number, Icon = new SymbolIcon(Symbol.Phone) };
                button.Click += PhoneButton_Click;
                PlaceAppBar.PrimaryCommands.Add(button);
            }
            if (detail.HasEmail)
            {
                var button = new AppBarButton { Label = "E-mail", Tag = detail.Email, Icon = new SymbolIcon(Symbol.Mail) };
                button.Click += EmailButton_Click;
                PlaceAppBar.PrimaryCommands.Add(button);
            }
            if (detail.HasWeb)
            {
                var button = new AppBarButton { Label = "Web", Tag = detail.WebUrl, Icon = new SymbolIcon(Symbol.Link) };
                button.Click += WebButton_Click;
                PlaceAppBar.PrimaryCommands.Add(button);
            }
        }

        /// <summary>TRANSIT-UI-PLAN.md Screen 1. Title/subtitle come from this detail response
        /// (authoritative - see PoiDetail.Title's own doc comment on why extend.signs[].title
        /// must NOT be used for this), then one mode tab per PoiDetail.TransportLines group
        /// (Tramvaje/Autobusy/...), opening on the group relevant to the tapped sign
        /// (Primary == true) and splitting that group's lines into "from this stop" vs "from
        /// other stops at the same station" against the tapped sign's own id - exactly the split
        /// TRANSIT-UI-PLAN.md's field-mapping table specifies.</summary>
        /// <summary>Shared by the normal path and the transit variant - a "pubt" detail response
        /// can carry a real gallery too (confirmed in POI-TRANSIT-STOPS-PLAN.md: "transit stops
        /// CAN have photos", e.g. Svinov mosty's gallery.total: 2), and PoiDetail parses
        /// GalleryPreviewUrlTemplate/GalleryTotal generically regardless of Source - the field
        /// was simply never rendered for a transit stop before now. PhotoImage is positioned
        /// before TransitPanel in the XAML precisely so this renders "on top", the same spot
        /// every other place uses.</summary>
        private void ApplyPreviewPhoto(PoiDetail detail)
        {
            if (string.IsNullOrEmpty(detail.GalleryPreviewUrlTemplate)) return;
            string url = ToPreviewImageUrl(detail.GalleryPreviewUrlTemplate);
            PhotoImage.Source = new BitmapImage(new Uri(url));
            PhotoImage.Visibility = Visibility.Visible;
        }

        private void ApplyTransitDetail(PoiDetail detail)
        {
            TransitPanel.Visibility = Visibility.Visible;
            ApplyPreviewPhoto(detail);

            // detail.Title carries an inline "♿" accessibility marker on the wire (see
            // POI-TRANSIT-STOPS-PLAN.md's CORRECTION section) - strip it out of the title text
            // and fold it into the subtitle instead of leaving it inline in the header.
            string title = detail.Title;
            bool wheelchair = false;
            if (!string.IsNullOrEmpty(title) && title.IndexOf('♿') >= 0)
            {
                wheelchair = true;
                title = title.Replace("♿", "").TrimEnd();
            }
            if (!string.IsNullOrEmpty(title)) HeaderBand.Title = title;

            if (!string.IsNullOrEmpty(detail.Specification))
            {
                TransitSubtitleText.Text = wheelchair ? detail.Specification + "   ♿" : detail.Specification;
                TransitSubtitleText.Visibility = Visibility.Visible;
            }

            _transitSignId = detail.Id;

            if (detail.TransportLines.Count == 0) return;

            BuildModeTabs(detail.TransportLines);

            PoiTransportLineGroup defaultGroup = null;
            foreach (PoiTransportLineGroup group in detail.TransportLines)
            {
                if (group.Primary) { defaultGroup = group; break; }
            }
            if (defaultGroup == null) defaultGroup = detail.TransportLines[0];

            SelectTransitGroup(defaultGroup);

            // Lazy, non-blocking - rows above already rendered without a designation prefix on
            // "Z jiných stanovišť" (see AddTransitLineRow); this fills that in once the batch
            // description() call resolves rather than delaying the whole section behind it.
            if (detail.Signs.Count > 0)
            {
                var ignored = LoadSignDesignationsAsync(detail.Signs);
            }
        }

        private async Task LoadSignDesignationsAsync(List<PoiSign> signs)
        {
            List<StopSignEntry> resolved = null;
            await Task.Run(() => resolved = StopSignsClient.ResolveDesignations(signs));
            if (resolved == null || resolved.Count == 0) return;

            _signDesignations = new Dictionary<long, string>();
            foreach (StopSignEntry entry in resolved) _signDesignations[entry.Id] = entry.Designation;

            // Re-render with the now-available designations - only meaningful if the user
            // hasn't already navigated away from this page while the fetch was in flight.
            if (_currentTransitGroup != null) SelectTransitGroup(_currentTransitGroup);
        }

        private void BuildModeTabs(List<PoiTransportLineGroup> groups)
        {
            ModeTabsPanel.Children.Clear();
            _modeTabBorders.Clear();

            // Two groups in practice (tram+bus, or bus+trolleybus) - a plain tappable Border
            // strip is enough; no need for a full segmented-control control template for that.
            foreach (PoiTransportLineGroup group in groups)
            {
                var text = new TextBlock
                {
                    Text = group.Label,
                    FontSize = 16,
                    FontWeight = FontWeights.SemiBold,
                };
                var border = new Border
                {
                    Padding = new Thickness(14, 6, 14, 6),
                    Margin = new Thickness(0, 0, 8, 0),
                    CornerRadius = new CornerRadius(16),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23)),
                    BorderThickness = new Thickness(2),
                    Background = new SolidColorBrush(Colors.Transparent),
                    Tag = group,
                    Child = text,
                };
                border.Tapped += ModeTab_Tapped;
                ModeTabsPanel.Children.Add(border);
                _modeTabBorders[group] = border;
            }
        }

        private void ModeTab_Tapped(object sender, TappedRoutedEventArgs e)
        {
            var group = ((FrameworkElement)sender).Tag as PoiTransportLineGroup;
            if (group != null) SelectTransitGroup(group);
        }

        /// <summary>Repaints the tab strip (selected = filled red, same accent this page already
        /// uses everywhere else) and rebuilds the two departure sections for one mode group -
        /// called both for the initial (Primary) group and on every later tab tap.</summary>
        private void SelectTransitGroup(PoiTransportLineGroup group)
        {
            _currentTransitGroup = group;

            foreach (KeyValuePair<PoiTransportLineGroup, Border> kv in _modeTabBorders)
            {
                bool selected = kv.Key == group;
                kv.Value.Background = new SolidColorBrush(selected
                    ? Color.FromArgb(255, 0xE8, 0x11, 0x23)
                    : Colors.Transparent);
                var text = kv.Value.Child as TextBlock;
                if (text != null)
                    text.Foreground = new SolidColorBrush(selected ? Colors.White : Color.FromArgb(255, 0x20, 0x20, 0x20));
            }

            FromThisStopPanel.Children.Clear();
            FromOtherStopsPanel.Children.Clear();

            bool anyFromHere = false, anyFromOther = false;
            foreach (PoiTransportLine line in group.Lines)
            {
                foreach (PoiTransportDeparture departure in line.Departures)
                {
                    // departures[].signId ties one direction of one line to the specific sign(s)
                    // it departs from - filtering against the TAPPED sign's own id is exactly
                    // the "Spoje odsud" / "Další spoje v okolí" split the reference screenshot
                    // showed (see POI-TRANSIT-STOPS-PLAN.md's "Scale, and the primary flag").
                    bool fromHere = departure.SignIds.Contains(_transitSignId);
                    // The designation prefix ("H3 → Dubina") only matters for rows that are NOT
                    // the tapped sign - a "Z tohoto stanoviště" row's sign is already known from
                    // the page's own header/subtitle, so it stays unprefixed like the mockup.
                    AddTransitLineRow(fromHere ? FromThisStopPanel : FromOtherStopsPanel, group, line, departure, !fromHere);
                    if (fromHere) anyFromHere = true; else anyFromOther = true;
                }
            }

            FromThisStopHeader.Visibility = anyFromHere ? Visibility.Visible : Visibility.Collapsed;
            FromOtherStopsHeader.Visibility = anyFromOther ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>One row: a line-number badge (filled when Night, same visual language as the
        /// reference screenshots), the direction's terminus, and its upcoming departure times.
        /// Tapping it opens ConnectionPage (TRANSIT-UI-PLAN.md build step 2) for the FULL
        /// timetable. The "from other stops" section doesn't show which specific sign a row
        /// departs from (that needs the batch "description" designation fetch - build step 3);
        /// it's just the line/terminus/times for now.</summary>
        /// <summary>"H3  " to prefix a "Z jiných stanovišť" row's terminus with, or "" while
        /// _signDesignations hasn't resolved yet (or has nothing for this departure's sign) -
        /// same graceful-miss contract as every other lazily-filled field on this page.</summary>
        private string DesignationPrefix(PoiTransportDeparture departure)
        {
            if (_signDesignations == null || departure.SignIds.Count == 0) return "";
            string designation;
            if (!_signDesignations.TryGetValue(departure.SignIds[0], out designation) || string.IsNullOrEmpty(designation)) return "";
            return designation + "  ";
        }

        private void AddTransitLineRow(StackPanel container, PoiTransportLineGroup group, PoiTransportLine line, PoiTransportDeparture departure, bool showDesignation)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 14),
                Background = new SolidColorBrush(Colors.Transparent), // needed for Tapped to hit-test at all
            };
            row.Tapped += (sender, e) => NavigateToConnection(group, line, departure);

            var badge = new Border
            {
                Background = new SolidColorBrush(line.Night ? Color.FromArgb(255, 0x4D, 0xA6, 0x21) : Colors.Transparent),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x4D, 0xA6, 0x21)),
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock
                {
                    Text = line.Title,
                    FontSize = 18,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(line.Night ? Colors.White : Color.FromArgb(255, 0x20, 0x20, 0x20)),
                },
            };
            row.Children.Add(badge);

            var textColumn = new StackPanel();
            textColumn.Children.Add(new TextBlock
            {
                Text = (showDesignation ? DesignationPrefix(departure) : "") + "→ " + (departure.Terminus ?? ""),
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0x20, 0x20, 0x20)),
                TextWrapping = TextWrapping.Wrap,
            });
            textColumn.Children.Add(new TextBlock
            {
                Text = FormatTransitTimes(departure.Times),
                FontSize = 15,
                Foreground = new SolidColorBrush(Colors.Gray),
                TextWrapping = TextWrapping.Wrap,
            });
            row.Children.Add(textColumn);

            container.Children.Add(row);
        }

        /// <summary>ConnectionNavigationArgs.Lines is the WHOLE sibling mode group, not just the
        /// tapped line - see that class's own doc comment on why (the line selector on
        /// ConnectionPage switches without a new detail() call).</summary>
        private void NavigateToConnection(PoiTransportLineGroup group, PoiTransportLine line, PoiTransportDeparture departure)
        {
            var sortedLines = new List<PoiTransportLine>(group.Lines);
            sortedLines.Sort((a, b) => CompareLineTitles(a.Title, b.Title));

            var navArgs = new ConnectionNavigationArgs
            {
                SignId = _transitSignId,
                StationTitle = HeaderBand.Title,
                Lines = sortedLines,
                InitialLineId = line.Id,
                InitialDirection = departure.Direction,
                Signs = _detail != null ? _detail.Signs : null,
            };
            (Windows.UI.Xaml.Window.Current.Content as Frame)?.Navigate(typeof(ConnectionPage), navArgs);
        }

        /// <summary>Numeric titles ("3", "19") sort as numbers (not "11" before "3"); a
        /// non-numeric title (rare - a few real captures had a bus line whose "title" was just
        /// its own long numeric id) sorts after every numeric one, then alphabetically.</summary>
        private static int CompareLineTitles(string a, string b)
        {
            int numA, numB;
            bool aIsNum = int.TryParse(a, out numA);
            bool bIsNum = int.TryParse(b, out numB);
            if (aIsNum && bIsNum) return numA.CompareTo(numB);
            if (aIsNum != bIsNum) return aIsNum ? -1 : 1;
            return string.CompareOrdinal(a, b);
        }

        private static string FormatTransitTimes(List<PoiTransportTime> times)
        {
            var parts = new List<string>();
            foreach (PoiTransportTime time in times)
            {
                string hm = ExtractHm(time.TimeIso);
                if (hm != null) parts.Add(hm);
            }
            return string.Join("   ", parts);
        }

        /// <summary>Pulls "HH:mm" straight out of "2026-09-04T22:09+02:00" instead of parsing
        /// the whole ISO-8601+offset value - this row only ever displays the clock time, never
        /// does timezone math with it.</summary>
        private static string ExtractHm(string iso)
        {
            if (string.IsNullOrEmpty(iso)) return null;
            int tIndex = iso.IndexOf('T');
            if (tIndex < 0 || iso.Length < tIndex + 6) return null;
            return iso.Substring(tIndex + 1, 5);
        }

        /// <summary>TRANSIT-UI-PLAN.md build step 3 - resolves every sign's real designation via
        /// ONE batched description() call (StopSignsClient, off the UI thread) and opens
        /// StopMapPage with the whole station, no sign highlighted (per that plan's own Screen 1
        /// mockup - PlacePage's own button shows the WHOLE station, not just the tapped pole).</summary>
        private async void ShowStopsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_detail == null || _detail.Signs.Count == 0) return;

            ShowStopsButton.IsEnabled = false;
            List<PoiSign> signsSnapshot = _detail.Signs;
            List<StopSignEntry> resolved = null;
            await Task.Run(() => resolved = StopSignsClient.ResolveDesignations(signsSnapshot));
            ShowStopsButton.IsEnabled = true;

            if (resolved == null || resolved.Count == 0) return; // graceful no-op - nothing to show

            var navArgs = new StopMapNavigationArgs { StationTitle = HeaderBand.Title, Signs = resolved, HighlightSignId = 0 };
            (Windows.UI.Xaml.Window.Current.Content as Frame)?.Navigate(typeof(StopMapPage), navArgs);
        }

        /// <summary>ISO weekday (1=Monday..7=Sunday, matches PoiOpeningDay.Weekday) -&gt; the
        /// two-letter abbreviation for the current UI language. Deliberately NOT
        /// CultureInfo/DateTimeFormatInfo.AbbreviatedDayNames: that would follow the phone's own
        /// culture rather than this app's Loc decision (which groups Slovak with Czech and sends
        /// everything else to English), so a German phone would get German day names inside an
        /// otherwise English UI. The column is a fixed 36px wide, so both languages have to fit
        /// in two characters - which they do.</summary>
        private static string WeekdayAbbreviation(int isoWeekday)
        {
            switch (isoWeekday)
            {
                case 1: return Loc.S("Weekday_Mon", "Po");
                case 2: return Loc.S("Weekday_Tue", "Út");
                case 3: return Loc.S("Weekday_Wed", "St");
                case 4: return Loc.S("Weekday_Thu", "Čt");
                case 5: return Loc.S("Weekday_Fri", "Pá");
                case 6: return Loc.S("Weekday_Sat", "So");
                case 7: return Loc.S("Weekday_Sun", "Ne");
                default: return "";
            }
        }

        private void ApplyReviews(List<PoiReviewInfo> reviews)
        {
            foreach (PoiReviewInfo review in reviews)
            {
                var block = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };

                var headerLine = new StackPanel { Orientation = Orientation.Horizontal };
                headerLine.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrEmpty(review.AuthorName) ? "Anonym" : review.AuthorName,
                    FontSize = 16,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 0x20, 0x20, 0x20)),
                });
                headerLine.Children.Add(new TextBlock
                {
                    Text = "  " + (review.Rating / 20.0).ToString("F1", CultureInfo.InvariantCulture) + " ★",
                    FontSize = 16,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 0x4D, 0xA6, 0x21)),
                });
                block.Children.Add(headerLine);

                if (!string.IsNullOrEmpty(review.UpdatedDate))
                {
                    block.Children.Add(new TextBlock
                    {
                        Text = review.UpdatedDate,
                        FontSize = 12,
                        Foreground = new SolidColorBrush(Colors.Gray),
                        Margin = new Thickness(0, 0, 0, 4),
                    });
                }

                if (!string.IsNullOrEmpty(review.Text))
                {
                    block.Children.Add(new TextBlock
                    {
                        Text = review.Text,
                        FontSize = 15,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 0x20, 0x20, 0x20)),
                        TextWrapping = TextWrapping.Wrap,
                    });
                }

                ReviewsPanel.Children.Add(block);
            }
        }

        /// <summary>The CDN's resize query DOES work - substituting BOTH "?fl=res,{width},
        /// {height},1" dimensions is what was unreliable (rejected most sizes with a 400,
        /// confirmed on a real device); leaving width EMPTY and specifying only height
        /// ("?fl=res,,{height},1") resizes proportionally and works for arbitrary values -
        /// confirmed directly (a 3.7MB original vs ~13KB at height 200), and is what actually
        /// fixes the real complaint here (this banner used to load the full multi-megabyte
        /// original for a 200-DIP-tall Image). 400 leaves real headroom for this control's own
        /// full page-width x 200 DIP box at the ~2-2.7x device pixel ratios this app targets -
        /// see PlaceGalleryPage's own ThumbnailHeight for the smaller grid-thumbnail case.</summary>
        private const int PreviewPhotoHeight = 400;

        private static string ToPreviewImageUrl(string urlOrTemplate)
        {
            int queryStart = urlOrTemplate.IndexOf('?');
            string bareUrl = queryStart >= 0 ? urlOrTemplate.Substring(0, queryStart) : urlOrTemplate;
            return bareUrl + "?fl=res,," + PreviewPhotoHeight.ToString(CultureInfo.InvariantCulture) + ",1";
        }

        private void PhotoImage_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (_args == null) return;
            (Windows.UI.Xaml.Window.Current.Content as Frame)?.Navigate(typeof(PlaceGalleryPage), _args);
        }

        /// <summary>PHONE-ROUTE-UI-PLAN.md screen 1 - used to hand off to WP8.1's built-in Maps
        /// app ("bingmaps:?rtp=~pos.{lat}_{lon}"); now navigates to this app's own RoutePlanPage
        /// instead, with this place as the destination. Posted via Dispatcher.RunAsync rather
        /// than called directly - navigating synchronously from an input handler crashes natively
        /// on this platform, see [[wp81-navigate-from-input-handler]]. (The old handler was
        /// "async void" with an await before its navigate-equivalent, which is why THAT was safe
        /// without this; a bare Frame.Navigate here would not be.)</summary>
        private void RouteButton_Click(object sender, RoutedEventArgs e)
        {
            if (_args == null) return;
            var navArgs = new RoutePlanNavigationArgs
            {
                DestName = _args.Title,
                DestLat = _args.Lat,
                DestLon = _args.Lon,
                DestId = _args.PoiId,
                DestSource = _args.Source,
            };

            var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                (Window.Current.Content as Frame)?.Navigate(typeof(RoutePlanPage), navArgs);
            });
        }

        // ---- Baťůžek (2026-09-13) ------------------------------------------------------------

        /// <summary>Reveals the backpack button and sets its own icon/label - called once
        /// LoadDetailAsync's response confirms there is a real, named place here (starring before
        /// then would save the "(bez názvu)"/loading placeholder as the title).</summary>
        private void EnableBackpackActions(bool isFavorite)
        {
            _isFavorite = isFavorite;
            _backpackButton.Visibility = Visibility.Visible;
            _reviewButton.Visibility = Visibility.Visible;
            ApplyBackpackButtonState();
        }

        /// <summary>Icon+label swap for the two states - BackpackAdd.png/"Do baťůžku" when not
        /// yet saved, BackpackRemove.png/"Odebrat z baťůžku" once it is. Same two real PNGs the
        /// user supplied for exactly this (Assets/icons/), not a text glyph.</summary>
        private void ApplyBackpackButtonState()
        {
            string iconFile = _isFavorite ? "BackpackRemove.png" : "BackpackAdd.png";
            _backpackButton.Icon = new BitmapIcon { UriSource = new Uri("ms-appx:///Assets/icons/" + iconFile) };
            _backpackButton.Label = _isFavorite
                ? Loc.S("Backpack_RemoveFromBackpack", "Odebrat z baťůžku")
                : Loc.S("Backpack_AddToBackpack", "Do baťůžku");
        }

        /// <summary>Builds the record from whatever this page currently knows - _args for the
        /// identity (Source/PoiId/Lat/Lon) and title, _detail.AddressText for the subtitle when
        /// the normal (non-transit) detail landed. ApplyTransitDetail overwrites HeaderBand.Title
        /// with the stop's own cleaned-up title (see that method's own "♿ marker" handling), so
        /// HeaderBand.Title - not _args.Title - is used here to pick up that correction too.</summary>
        private BackpackRecord BuildRecordFromCurrentPlace()
        {
            return new BackpackRecord
            {
                Source = _args.Source ?? "",
                PoiId = _args.PoiId,
                Title = HeaderBand.Title,
                Subtitle = _detail?.AddressText ?? "",
                Lat = _args.Lat,
                Lon = _args.Lon,
            };
        }

        /// <summary>_starBusy guards against a double-tap firing two overlapping background
        /// writes - the SECOND tap while one is still in flight is simply ignored, same as
        /// ClearRenderedCacheButton_Click's own IsEnabled-during-work pattern in SettingsPage,
        /// just without disabling the button visually.</summary>
        private async void BackpackButton_Click(object sender, RoutedEventArgs e)
        {
            if (_starBusy || _args == null) return;
            _starBusy = true;

            bool nowFavorite = !_isFavorite;
            string source = _args.Source ?? "";
            long poiId = _args.PoiId;

            if (nowFavorite)
            {
                BackpackRecord record = BuildRecordFromCurrentPlace();
                await Task.Run(() => BackpackStore.AddFavorite(record));
            }
            else
            {
                await Task.Run(() => BackpackStore.RemoveFavorite(source, poiId));
            }

            // Set AFTER the write succeeds - if this page is somehow still around after a slow
            // write, the icon then reflects what's actually on disk, not what was merely
            // requested.
            _isFavorite = nowFavorite;
            ApplyBackpackButtonState();
            _starBusy = false;
        }

        private async void PhoneButton_Click(object sender, RoutedEventArgs e)
        {
            string number = ((AppBarButton)sender).Tag as string;
            if (string.IsNullOrEmpty(number)) return;
            try { await Launcher.LaunchUriAsync(new Uri("tel:" + number)); }
            catch { }
        }

        private async void EmailButton_Click(object sender, RoutedEventArgs e)
        {
            string address = ((AppBarButton)sender).Tag as string;
            if (string.IsNullOrEmpty(address)) return;
            try { await Launcher.LaunchUriAsync(new Uri("mailto:" + address)); }
            catch { }
        }

        private async void WebButton_Click(object sender, RoutedEventArgs e)
        {
            string url = ((AppBarButton)sender).Tag as string;
            if (string.IsNullOrEmpty(url)) return;
            try { await Launcher.LaunchUriAsync(new Uri(url)); }
            catch { }
        }
    }
}
