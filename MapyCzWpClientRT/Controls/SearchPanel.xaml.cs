using System;
using System.Collections.Generic;
using System.Globalization;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Shapes;
using MapRender.Poi;
using MapRender.Search;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Map;
using MapyCzWpClientRT.Modules.Search;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Controls
{
    /// <summary>
    /// Code-behind for the search dropdown/drawer/card state machine - see SearchPanel.xaml's
    /// own doc comment and br4-research/PHONE-SEARCH-UI-PLAN.md for the full design. Driven by
    /// MapView (OnQueryChanged/SubmitSearch/Clear/TryHandleBackPress - all called from there,
    /// this control never touches Frame/Page navigation types itself, same "a module never
    /// touches a platform type directly" discipline the map modules follow) and by the bus
    /// (GpsFixChanged for distance; OpenPlaceRequested published outward, already wired in
    /// MapView to open PlacePage).
    ///
    /// Talks to SearchPinsModule (map-space pins - built after this, per explicit request, so
    /// it could be verified against real search results instead of fabricated data) purely over
    /// the bus, via SearchResultsChanged/SearchSelectionChanged/SearchCleared - see each
    /// message's own doc comment in Core/Messages.cs. SearchSelectionChanged is bidirectional
    /// (a drawer-row/card-back-button selection here, or a direct pin tap on the map) - see
    /// PublishSelection's own doc comment for the echo-suppression this relies on to avoid a
    /// publish loop.
    /// </summary>
    public sealed partial class SearchPanel : UserControl
    {
        private IModuleBus _bus;
        private IBackgroundRunner _background;
        private IDispatcher _ui;
        private IMapViewTransform _view;

        private List<SearchResultItem> _results = new List<SearchResultItem>();
        private int _selectedIndex = -1;

        /// <summary>True when the card currently shown was reached from the drawer (tapping a
        /// row) - false when it was reached directly from a suggestion (PHONE-SEARCH-UI-PLAN.md
        /// "the one edge case the sketch doesn't cover"). Governs what CardBackButton goes back
        /// to: the drawer, or straight to idle.</summary>
        private bool _cameFromDrawer;

        private bool _hasGpsFix;
        private double _gpsLat, _gpsLon;

        /// <summary>True only for the duration of this control's own SearchSelectionChanged
        /// publish - see PublishSelection's own doc comment.</summary>
        private bool _publishingSelection;

        /// <summary>Guards against an in-flight suggest/search response for an OLDER query
        /// overwriting what's on screen for a newer one - incremented on every new
        /// debounce-fired suggest call and every submit; a background response whose captured
        /// id no longer matches is silently dropped.</summary>
        private long _requestId;

        private readonly DispatcherTimer _suggestDebounce;
        private string _pendingQuery;
        private const int SuggestDebounceMs = 300;

        /// <summary>Raised when a tapped suggestion has no place id (a bare address/"did you
        /// mean" style hit) and this control re-runs it as a full search - MapView listens so
        /// the visible TextBox text stays in sync with what's actually being searched, rather
        /// than showing whatever the user had typed before tapping the suggestion.</summary>
        public event Action<string> QueryTextShouldChange;

        // Explicit request: the drawer's original fixed height ("400") covered most of the map,
        // hiding the very pins a result row exists to locate. Tall is now noticeably shorter, and
        // DrawerToggleHandle_Tapped lets the user shrink it further to ~2 rows on demand.
        private const double DrawerTallHeight = 320;
        private const double DrawerShortHeight = 150;
        private bool _drawerTall = true;

        // Card doesn't scale with content the way the drawer's list does - one row plus two
        // buttons is a effectively-constant height - so this is a measured constant rather than
        // read back from ActualHeight (which wouldn't be valid until after a layout pass anyway).
        private const double CardPanelHeight = 172;

        // ----- PHONE-SEARCH-PHOTOS-PLAN.md: batched photo fetch -----

        /// <summary>The last search/suggestion-shortcut phrase, threaded into every photo batch
        /// request's own "query" field (sent as-captured from the real client - see the plan's
        /// own "not decided yet" note on whether this is actually load-bearing).</summary>
        private string _lastQuery = "";

        /// <summary>Session-lifetime cache, keyed by PoiPhotoBatchProtocol.Key(source,id) - the
        /// same POI can resurface across different searches (or between the drawer and its own
        /// card), so a result already resolved once never needs a second network round trip.</summary>
        private readonly Dictionary<string, ResolvedThumbnail> _photoUrlCache = new Dictionary<string, ResolvedThumbnail>();

        /// <summary>Bumped every time ShowDrawer/ShowCard rebuild rows - an in-flight batch fetch
        /// whose id no longer matches belongs to a row set that's already been torn down
        /// (Children.Clear()'d) or replaced, so its completion is dropped rather than touching
        /// stale/disposed Image elements. Same supersede pattern _requestId already uses for
        /// suggest/search.</summary>
        private long _photoRequestId;

        public SearchPanel()
        {
            InitializeComponent();
            _suggestDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SuggestDebounceMs) };
            _suggestDebounce.Tick += SuggestDebounce_Tick;
            Loc.ApplyContent(CardBackButton, "Common_Back");
            Loc.ApplyContent(CardDetailButton, "Common_Detail");
        }

        public void Initialize(IModuleBus bus, IBackgroundRunner background, IDispatcher ui, IMapViewTransform view)
        {
            _bus = bus;
            _background = background;
            _ui = ui;
            _view = view;

            // Same cache-the-latest-fix shape GpsButtonModule already uses for its own tap
            // handler - see that module's own doc comment.
            bus.Subscribe<GpsFixChanged>(msg =>
            {
                _hasGpsFix = msg.HasFix;
                _gpsLat = msg.Latitude;
                _gpsLon = msg.Longitude;
            });

            // The other direction of SearchSelectionChanged - a pin tapped directly on the map
            // (SearchPinsModule) shows the matching card here too, same as tapping its drawer
            // row would. _publishingSelection filters out the echo of this control's OWN
            // publishes (ModuleBus.Publish invokes every subscriber including the publisher's
            // own, per that class's own doc comment) - without it, ShowCard's call to
            // PublishSelection would re-enter this handler and redundantly rebuild the same UI a
            // second time for every locally-originated selection.
            bus.Subscribe<SearchSelectionChanged>(msg =>
            {
                if (_publishingSelection) return;
                if (msg.Index >= 0 && msg.Index < _results.Count)
                {
                    // An externally-originated selection (a map pin) only ever exists while the
                    // full result set is in play (state 3) - a lone suggestion-shortcut pin
                    // (state 4 reached directly) has nothing to tap on the map besides itself.
                    _cameFromDrawer = true;
                    ShowCard(msg.Index);
                }
                else if (_results.Count > 0)
                {
                    ShowDrawer();
                }
            });
        }

        /// <summary>Stops a tap anywhere on this control's own visible surfaces
        /// (SuggestOverlay/DrawerPanel/CardPanel - see RootPanel's own XAML comment) from
        /// bubbling into MapView's RootGrid_Tapped, which runs its own independent map-content
        /// tap dispatch (POI icons, search pins, ...) by screen coordinates - without this, a tap
        /// on e.g. a drawer row that happened to sit over a POI icon on the map underneath fired
        /// BOTH: this control's own row handler opened a card/suggestion AND the POI icon
        /// directly behind it (same screen point) opened its own chooser/place page.</summary>
        private void RootPanel_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
        }

        // ----- entry points MapView's SearchBox handlers call -----

        /// <summary>Called on every keystroke. Debounces (SuggestDebounceMs) before actually
        /// hitting the network - a suggest call per keystroke would hammer the user's own proxy
        /// for nothing (see SuggestClient's own doc comment on this endpoint family).</summary>
        public void OnQueryChanged(string text)
        {
            _suggestDebounce.Stop();
            if (string.IsNullOrEmpty(text))
            {
                ShowHistory();
                return;
            }
            _pendingQuery = text;
            _suggestDebounce.Start();
        }

        /// <summary>The last few searches, as the suggestion list (the search bar was tapped with nothing typed). Nothing to show = nothing shown.</summary>
        public void ShowHistory()
        {
            _suggestDebounce.Stop();
            List<SuggestItem> history = SearchHistoryStore.Load();
            if (history.Count == 0) { HideSuggestions(); return; }
            ShowSuggestions(history);
        }

        private void SuggestDebounce_Tick(object sender, object e)
        {
            _suggestDebounce.Stop();
            RunSuggest(_pendingQuery);
        }

        /// <summary>Enter/submit - runs the full search (state 2 -&gt; 3).</summary>
        public void SubmitSearch(string text)
        {
            _suggestDebounce.Stop();
            HideSuggestions();
            if (string.IsNullOrEmpty(text)) return;
            SearchHistoryStore.Add(new SuggestItem { Text = text.Trim() });
            RunFullSearch(text);
        }

        /// <summary>The TopBar's clear ("x") button - back to state 1 entirely.</summary>
        public void Clear()
        {
            _lookupId++;
            _suggestDebounce.Stop();
            HideSuggestions();
            ReturnToIdle();
        }

        /// <summary>MapPage's IBackPressOverride, via MapView, unwinds one state at a time:
        /// card -&gt; drawer (or idle, per _cameFromDrawer) -&gt; drawer -&gt; idle. Returns false
        /// once there's nothing left for this control to consume, so the hardware back button
        /// falls through to the normal GoBack()-or-do-nothing-on-root behaviour.</summary>
        public bool TryHandleBackPress()
        {
            if (SuggestOverlay.Visibility == Visibility.Visible)
            {
                HideSuggestions();
                return true;
            }
            if (CardPanel.Visibility == Visibility.Visible)
            {
                if (_cameFromDrawer) ShowDrawer(); else ReturnToIdle();
                return true;
            }
            if (DrawerPanel.Visibility == Visibility.Visible)
            {
                ReturnToIdle();
                return true;
            }
            return false;
        }

        /// <summary>Fully collapses the drawer/card and tells SearchPinsModule to remove every
        /// pin - the single place every "give up on this search" path (the TopBar's clear
        /// button, backing out of the drawer, backing out of a suggestion-shortcut card) goes
        /// through, so they can't drift out of sync with each other.</summary>
        private void ReturnToIdle()
        {
            HideDrawer();
            HideCard();
            _results.Clear();
            _selectedIndex = -1;
            _bus.Publish(new SearchCleared());
            PublishBottomPanelHeight();
        }

        /// <summary>Tall/short toggle for the drawer - the drag-handle bar at its top
        /// (DrawerToggleHandle in the XAML). Only meaningful while the drawer is actually
        /// visible, but harmless either way (ApplyDrawerHeight just sets a MaxHeight nothing is
        /// currently showing).</summary>
        private void DrawerToggleHandle_Tapped(object sender, TappedRoutedEventArgs e)
        {
            _drawerTall = !_drawerTall;
            ApplyDrawerHeight();
            PublishBottomPanelHeight();
        }

        private void ApplyDrawerHeight()
        {
            DrawerPanel.MaxHeight = _drawerTall ? DrawerTallHeight : DrawerShortHeight;
        }

        /// <summary>Tells anything that self-positions from the bottom of the screen
        /// (GpsButtonModule's "center on me" button) how much of it is currently covered - see
        /// BottomPanelHeightChanged's own doc comment. Called after every visibility/height
        /// change to either the drawer or the card, so it can't drift out of sync with what's
        /// actually on screen.</summary>
        private void PublishBottomPanelHeight()
        {
            double height = 0;
            if (CardPanel.Visibility == Visibility.Visible) height = CardPanelHeight;
            else if (DrawerPanel.Visibility == Visibility.Visible) height = _drawerTall ? DrawerTallHeight : DrawerShortHeight;
            _bus.Publish(new BottomPanelHeightChanged { Height = height });
        }

        // ----- suggest (state 2) -----

        private void RunSuggest(string phrase)
        {
            long requestId = ++_requestId;
            MapViewState view = _view.Current;
            double centerLat, centerLon;
            CenterLatLon(view, out centerLat, out centerLon);
            double userLat = _hasGpsFix ? _gpsLat : 0;
            double userLon = _hasGpsFix ? _gpsLon : 0;

            _background.Run("Suggest " + phrase, () =>
            {
                List<SuggestItem> items = SuggestClient.SearchSuggest(phrase, centerLon, centerLat, view.Zoom, userLat, userLon, 0);
                _ui.RunOnUiThread(() =>
                {
                    if (requestId != _requestId) return; // a newer keystroke/submit superseded this
                    ShowSuggestions(items);
                });
            },
            ex => { /* graceful miss, per every other client's contract - nothing to show */ });
        }

        private void ShowSuggestions(List<SuggestItem> items)
        {
            SuggestListPanel.Children.Clear();
            if (items == null || items.Count == 0)
            {
                SuggestOverlay.Visibility = Visibility.Collapsed;
                return;
            }

            foreach (SuggestItem item in items)
            {
                if (item == null) continue; // defensive - SuggestClient already filters these, but never trust a list crossing a network boundary twice
                SuggestItem captured = item; // per-iteration capture for the Tapped closure
                // Background=Transparent (not left null) - a Grid with no brush at all isn't
                // hit-tested over its empty area in WinRT, so an unset Background here would
                // leave most of the row untappable (only the text glyphs themselves would
                // register a tap). Same fix applied in BuildResultRow below.
                var row = new Grid { Margin = new Thickness(16, 10, 16, 10), Background = new SolidColorBrush(Colors.Transparent) };
                var stack = new StackPanel();
                stack.Children.Add(new TextBlock
                {
                    Text = item.Text ?? "",
                    FontSize = 17,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0x20, 0x20, 0x20)),
                });
                if (!string.IsNullOrEmpty(item.Subtitle))
                {
                    stack.Children.Add(new TextBlock
                    {
                        Text = item.Subtitle,
                        FontSize = 13,
                        Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0x80, 0x80, 0x80)),
                        Margin = new Thickness(0, 2, 0, 0),
                    });
                }
                row.Children.Add(stack);
                row.Tapped += (s, e) => HandleSuggestionTapped(captured);
                SuggestListPanel.Children.Add(row);

                // Unconditional (including after the last row - a harmless trailing hairline),
                // same convention ShowDrawer's own row loop uses below. The previous version
                // compared SuggestListPanel.Children.Count (rows AND dividers already added,
                // mixed) against items.Count - a meaningless comparison that produced wrong
                // divider placement and made a blank/text-less row (see SuggestItem's own doc
                // comment on the field-name bug that caused that) look like an oversized extra
                // row.
                SuggestListPanel.Children.Add(new Rectangle { Height = 1, Fill = new SolidColorBrush(Color.FromArgb(0x22, 0, 0, 0)) });
            }

            SuggestOverlay.Visibility = Visibility.Visible;
        }

        private void HideSuggestions()
        {
            SuggestOverlay.Visibility = Visibility.Collapsed;
        }

        private void SuggestScrim_Tapped(object sender, TappedRoutedEventArgs e)
        {
            HideSuggestions();
        }

        /// <summary>A suggestion with a known place (HasPlaceId) skips the drawer entirely and
        /// goes straight to the card, per the explicit request. One with only a position
        /// re-centers the map but has nothing to show a card FOR (no id/source to open a place
        /// page with) - PoiModule's PlacePage contract needs both. One with neither is treated
        /// as plain query text and re-run as a full search, same as pressing Enter.</summary>
        private void HandleSuggestionTapped(SuggestItem item)
        {
            HideSuggestions();
            SearchHistoryStore.Add(item);

            if (item.HasPosition)
                _bus.Publish(new CenterMapRequested { Latitude = item.Lat, Longitude = item.Lon });

            if (item.HasPlaceId)
            {
                _results = new List<SearchResultItem>
                {
                    new SearchResultItem
                    {
                        Id = item.Id,
                        Source = item.Source,
                        Title = item.Text,
                        SecondRow = item.Subtitle,
                        Lat = item.Lat,
                        Lon = item.Lon,
                    },
                };
                // ShowCard only publishes the SELECTION - SearchPinsModule needs the (one-item)
                // result list itself too, which ShowDrawer would normally have published on the
                // way here. This shortcut skips the drawer entirely, so publish it directly.
                _bus.Publish(new SearchResultsChanged { Results = _results });
                _cameFromDrawer = false;
                _lastQuery = item.Text ?? "";
                ShowCard(0);
                return;
            }

            if (item.HasPosition)
            {
                // A position but no place (a locality, a street): it still gets a pin and a card at once, from what the suggestion says. The
                // search is then asked for the same name near that spot, and when it finds the real place the card is replaced by it - that one
                // has an id, so its detail can be opened.
                _results = new List<SearchResultItem>
                {
                    new SearchResultItem { Title = item.Text, SecondRow = item.Subtitle, Lat = item.Lat, Lon = item.Lon },
                };
                _bus.Publish(new SearchResultsChanged { Results = _results });
                _cameFromDrawer = false;
                _lastQuery = item.Text ?? "";
                ShowCard(0);
                LookUpPlaceAt(item);
                return;
            }

            // Neither a place nor a position - only usable as query text.
            QueryTextShouldChange?.Invoke(item.Text);
            SubmitSearch(item.Text);
        }

        private long _lookupId;

        /// <summary>Finds the place a position-only suggestion stands for (same name, within ~400 m) and swaps it into the open card.</summary>
        private void LookUpPlaceAt(SuggestItem item)
        {
            long lookup = ++_lookupId;
            MapViewState view = _view.Current;
            BoundingBox box = BoundingBox.FromCenter(item.Lon, item.Lat, 16, Math.Max(view.ViewportWidth, 600), Math.Max(view.ViewportHeight, 800));
            _background.Run("Suggestion place " + item.Text, () =>
            {
                List<SearchResultItem> items = SearchClient.SearchFinal(item.Text, box, 16);
                SearchResultItem best = null;
                double bestDistance = 400.0;
                foreach (SearchResultItem r in items ?? new List<SearchResultItem>())
                {
                    if (r.Id == 0 || string.IsNullOrEmpty(r.Source)) continue;
                    if (r.Title == null || r.Title.IndexOf(item.Text ?? "", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    double dy = (r.Lat - item.Lat) * 111320.0;
                    double dx = (r.Lon - item.Lon) * 111320.0 * Math.Cos(item.Lat * Math.PI / 180.0);
                    double d = Math.Sqrt(dx * dx + dy * dy);
                    if (d < bestDistance) { bestDistance = d; best = r; }
                }
                if (best == null) return;
                _ui.RunOnUiThread(() =>
                {
                    // The user has moved on (another card, a new search, closed it): leave it be.
                    if (lookup != _lookupId || CardPanel.Visibility != Visibility.Visible || _results.Count != 1) return;
                    _results = new List<SearchResultItem> { best };
                    _bus.Publish(new SearchResultsChanged { Results = _results });
                    ShowCard(0);
                });
            }, ex => { });
        }

        // ----- full search (state 3) -----

        private void RunFullSearch(string phrase)
        {
            long requestId = ++_requestId;
            _lastQuery = phrase ?? "";
            MapViewState view = _view.Current;
            double centerLat, centerLon;
            CenterLatLon(view, out centerLat, out centerLon);
            BoundingBox box = BoundingBox.FromCenter(centerLon, centerLat, view.Zoom, view.ViewportWidth, view.ViewportHeight);

            ShowDrawerLoading();

            _background.Run("Search " + phrase, () =>
            {
                List<SearchResultItem> items = SearchClient.SearchFinal(phrase, box, view.Zoom);
                _ui.RunOnUiThread(() =>
                {
                    if (requestId != _requestId) return;
                    _results = items ?? new List<SearchResultItem>();
                    SortResultsByDistance();
                    _selectedIndex = -1;
                    ShowDrawer();
                });
            },
            ex =>
            {
                _ui.RunOnUiThread(() =>
                {
                    if (requestId != _requestId) return;
                    _results = new List<SearchResultItem>();
                    ShowDrawer();
                });
            });
        }

        private void ShowDrawerLoading()
        {
            CardPanel.Visibility = Visibility.Collapsed;
            ResultsListPanel.Children.Clear();
            DrawerStatusText.Text = Loc.S("Search_Searching", "Hledání…");
            DrawerStatusText.Visibility = Visibility.Visible;
            ApplyDrawerHeight();
            DrawerPanel.Visibility = Visibility.Visible;
            PublishBottomPanelHeight();

            // Drop whatever pins the PREVIOUS search left up while this one is in flight, rather
            // than leaving stale ones on screen until the new results arrive.
            _bus.Publish(new SearchCleared());
        }

        private void ShowDrawer()
        {
            CardPanel.Visibility = Visibility.Collapsed;
            ResultsListPanel.Children.Clear();
            _selectedIndex = -1;
            ApplyDrawerHeight();

            // Published on every call, including "back to drawer from the card" - re-announcing
            // the same list SearchPinsModule already has is harmless (it just rebuilds
            // identical pins), and keeps this the single source of truth rather than special-
            // casing which callers need it.
            _bus.Publish(new SearchResultsChanged { Results = _results });
            PublishSelection(-1);

            if (_results.Count == 0)
            {
                DrawerStatusText.Text = Loc.S("Search_NoResults", "Nic nenalezeno.");
                DrawerStatusText.Visibility = Visibility.Visible;
                DrawerPanel.Visibility = Visibility.Visible;
                PublishBottomPanelHeight();
                return;
            }

            DrawerStatusText.Visibility = Visibility.Collapsed;

            // ResultsListPanel isn't virtualized - every result row is built up front regardless
            // of scroll position, so "the rows just built" and "the rows currently visible" are
            // the same set here. See BuildResultRow/FetchPhotosForResults's own doc comments.
            var iconsByKey = new Dictionary<string, Image>();
            for (int i = 0; i < _results.Count; i++)
            {
                int index = i; // per-iteration capture
                SearchResultItem resultItem = _results[i];
                Image iconImage;
                Grid row = BuildResultRow(resultItem, out iconImage);
                iconsByKey[PoiPhotoBatchProtocol.Key(resultItem.Source, resultItem.Id)] = iconImage;
                row.Margin = new Thickness(16, 10, 16, 10);
                row.Tapped += (s, e) =>
                {
                    _cameFromDrawer = true;
                    ShowCard(index);
                };
                ResultsListPanel.Children.Add(row);
                ResultsListPanel.Children.Add(new Rectangle { Height = 1, Fill = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)) });
            }

            DrawerPanel.Visibility = Visibility.Visible;
            PublishBottomPanelHeight();
            FetchPhotosForResults(_results, iconsByKey);
        }

        private void HideDrawer()
        {
            DrawerPanel.Visibility = Visibility.Collapsed;
        }

        // ----- selected-place card (state 4) -----

        private void ShowCard(int index)
        {
            if (index < 0 || index >= _results.Count) return;
            _selectedIndex = index;
            SearchResultItem item = _results[index];

            CardRowHost.Children.Clear();
            Image iconImage;
            Grid row = BuildResultRow(item, out iconImage);
            CardRowHost.Children.Add(row);

            CardDetailButton.Visibility = item.Id != 0 && !string.IsNullOrEmpty(item.Source) ? Visibility.Visible : Visibility.Collapsed;
            DrawerPanel.Visibility = Visibility.Collapsed;
            CardPanel.Visibility = Visibility.Visible;
            PublishSelection(index);
            PublishBottomPanelHeight();
            FetchPhotosForResults(new List<SearchResultItem> { item },
                new Dictionary<string, Image> { { PoiPhotoBatchProtocol.Key(item.Source, item.Id), iconImage } });

            // Center the map on the selection (keeps the user's current zoom, same as tapping
            // the GPS button). No drawer-offset adjustment yet (that needs the pin plan's own
            // CenterMapRequested/ScreenOffsetY, not built here) - with a half-screen card open,
            // "centered" can still land the pin behind it; a real device check will show whether
            // that's actually worth the extra message.
            _bus.Publish(new CenterMapRequested { Latitude = item.Lat, Longitude = item.Lon });
        }

        private void HideCard()
        {
            CardPanel.Visibility = Visibility.Collapsed;
        }

        /// <summary>Publishes SearchSelectionChanged, flagged so THIS control's own subscription
        /// (see Initialize) recognizes the message as its own echo and does nothing - ModuleBus
        /// delivers a publish to every subscriber including the publisher itself, so without
        /// this guard ShowCard would immediately re-enter via that subscription and rebuild the
        /// same card a second time for nothing.</summary>
        private void PublishSelection(int index)
        {
            _publishingSelection = true;
            try { _bus.Publish(new SearchSelectionChanged { Index = index }); }
            finally { _publishingSelection = false; }
        }

        private void CardBackButton_Click(object sender, RoutedEventArgs e)
        {
            if (_cameFromDrawer) ShowDrawer(); else ReturnToIdle();
        }

        private void CardDetailButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedIndex < 0 || _selectedIndex >= _results.Count) return;
            SearchResultItem item = _results[_selectedIndex];

            // MapView already subscribes OpenPlaceRequested and turns it into a PlacePage
            // navigation via NavigateOnFreshDispatcherTurn - the exact same path a tapped POI
            // icon uses. Publishing from a Click handler is safe for the same reason that path
            // already is: MapView's subscription defers the actual Frame.Navigate to a fresh
            // dispatcher turn, never calling it synchronously from inside this event.
            _bus.Publish(new OpenPlaceRequested
            {
                PoiId = item.Id,
                Title = item.Title,
                Source = item.Source,
                Lat = item.Lat,
                Lon = item.Lon,
            });
        }

        // ----- shared row builder (drawer row AND card header use the same 3-column template,
        // so a selected item visually "lifts" out of the list it came from) -----

        private Grid BuildResultRow(SearchResultItem item, out Image iconImage)
        {
            // Background=Transparent, same reasoning as the suggestion row above - otherwise
            // only the icon/text glyphs themselves would register a drawer-row tap.
            var grid = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconBorder = new Border
            {
                Width = 48,
                Height = 48,
                Background = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(0, 0, 12, 0),
            };

            // Always create the Image up front (even with nothing to show yet) and hand it back
            // via iconImage - FetchPhotosForResults/ApplyPhotoToIcon need a live reference to
            // fill in once a batched PoiPhotoBatchProtocol fetch resolves asynchronously, per
            // PHONE-SEARCH-PHOTOS-PLAN.md. /api/search's own IconUrl (populated for a minority of
            // real results) is used immediately here as a zero-cost fallback - no network round
            // trip needed for those rows, unlike the batch fetch this control fires afterward for
            // everything IconUrl didn't already cover.
            // RenderTransformOrigin (0.5,0.5) set unconditionally - harmless at the default
            // Angle=0 SetIconUrl leaves a plain fallback/no-photo Image at, and means the actual
            // RotateTransform SetIconUrl adds for a real photo rotates around the icon's own
            // centre rather than its top-left corner.
            iconImage = new Image { Stretch = Stretch.UniformToFill, RenderTransformOrigin = new Point(0.5, 0.5) };
            iconBorder.Child = iconImage;

            string cacheKey = PoiPhotoBatchProtocol.Key(item.Source, item.Id);
            ResolvedThumbnail cached;
            if (_photoUrlCache.TryGetValue(cacheKey, out cached)) SetIconUrl(iconImage, cached.Url, cached.RotationDegrees);
            // /api/search's own IconUrl field is a separate, already-resolved icon (not one of
            // this class's rotate-flagged templates) - no rotation to apply.
            else if (!string.IsNullOrEmpty(item.IconUrl)) SetIconUrl(iconImage, item.IconUrl, 0);

            Grid.SetColumn(iconBorder, 0);
            grid.Children.Add(iconBorder);

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontSize = 18,
                Foreground = new SolidColorBrush(Colors.White),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            if (!string.IsNullOrEmpty(item.SecondRow))
            {
                textStack.Children.Add(new TextBlock
                {
                    Text = item.SecondRow,
                    FontSize = 14,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xC0, 0xC0, 0xC0)),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 2, 0, 0),
                });
            }
            Grid.SetColumn(textStack, 1);
            grid.Children.Add(textStack);

            var distanceText = new TextBlock
            {
                Text = FormatDistance(item),
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xC0, 0xC0, 0xC0)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            Grid.SetColumn(distanceText, 2);
            grid.Children.Add(distanceText);

            return grid;
        }

        /// <summary>Points an Image at a URL via a fresh BitmapImage - direct load, same as
        /// PlacePage's own cover photo (see SearchPhotoClient's own doc comment on why this
        /// control doesn't need MapyHttpClient/a fetch-then-marshal step for this: the sdn.cz
        /// media CDN these URLs point at is plain, open, unauthenticated HTTPS, confirmed
        /// reachable on-device). A malformed URL is swallowed - same graceful-miss contract as
        /// every other lookup here; the icon slot just stays blank rather than throwing.
        ///
        /// rotationDegrees applies a RotateTransform client-side instead of asking sdn.cz to
        /// rotate the image itself - see PoiPhotoBatchProtocol.ResolveThumbnailUrl's own doc
        /// comment for why (real-device finding, 2026-09-11: the CDN 400s on a combined
        /// rotate+resize `fl=` flag). 0 for the common no-rotation case is a cheap no-op transform.
        ///
        /// ImageFailed IS subscribed (unlike a bare `new BitmapImage(uri)`) - BitmapImage fails
        /// COMPLETELY SILENTLY on a load error otherwise (no exception, nothing in the console,
        /// just a permanently blank Image), which is exactly the lesson from this control's own
        /// earlier icon-loading bug this session. Without this, "the FRPC layer resolved a real
        /// photo URL but the row still shows nothing" would be indistinguishable from "the FRPC
        /// layer never got a photo for this one" in the log.</summary>
        private static void SetIconUrl(Image image, string url, int rotationDegrees)
        {
            image.RenderTransform = rotationDegrees == 0 ? null : new RotateTransform { Angle = rotationDegrees };

            var bitmap = new BitmapImage();
            bitmap.ImageFailed += (s, e) =>
                System.Diagnostics.Debug.WriteLine("[SearchPhoto] image FAILED to load " + url + " - " + e.ErrorMessage);
            image.Source = bitmap;
            try { bitmap.UriSource = new Uri(url); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[SearchPhoto] bad URI " + url + " - " + ex); }
        }

        /// <summary>PHONE-SEARCH-PHOTOS-PLAN.md steps 3-4: fires batched PoiPhotoBatchProtocol
        /// request(s) for every item in the given set that isn't already known from an earlier
        /// batch this session (_photoUrlCache) - iconsByKey lets the async completion find the
        /// right Image without holding onto row Grids/indices that may have been torn down by
        /// then; _photoRequestId's supersede check is what makes that safe even if it WAS torn
        /// down (ShowDrawer/ShowCard rebuild rows and bump it before this could ever fire against
        /// a stale Image).
        ///
        /// The one real captured sample of this endpoint (poiag_photorequest.txt) was a 15-id
        /// batch - there's no evidence the server answers a much bigger single request (this
        /// control's own non-virtualized drawer can easily build 50+ rows) with full coverage
        /// rather than silently truncating, so requests are split into chunks no larger than the
        /// proven-working size. Chunks are sent SEQUENTIALLY from one background task, not as N
        /// parallel _background.Run calls - simpler to reason about/log, and avoids finding out
        /// the hard way whether the shared MapyHttpClient/this device's WinRT HttpClient (or the
        /// user's own proxy, if configured) has trouble with several concurrent POSTs to the same
        /// endpoint.</summary>
        private const int PhotoBatchChunkSize = 15;

        private void FetchPhotosForResults(List<SearchResultItem> items, Dictionary<string, Image> iconsByKey)
        {
            var toFetch = new List<PoiPhotoRequestItem>();
            var seen = new HashSet<string>();
            foreach (SearchResultItem item in items)
            {
                if (string.IsNullOrEmpty(item.Source)) continue;
                string key = PoiPhotoBatchProtocol.Key(item.Source, item.Id);
                if (!seen.Add(key)) continue; // a duplicate (source,id) in one result set - ask once
                // Deliberately does NOT skip items that already show something via
                // BuildResultRow's IconUrl fallback - that field is a separate, small 40px icon
                // from /api/search itself (SearchResultItem.IconUrl's own doc comment), not
                // necessarily the same photo this batch call resolves, and only ever a placeholder
                // until this authoritative fetch lands. Only a result already resolved by an
                // EARLIER batch this session (_photoUrlCache) is skipped.
                if (_photoUrlCache.ContainsKey(key)) continue;
                toFetch.Add(new PoiPhotoRequestItem(item.Source, item.Id));
            }
            if (toFetch.Count == 0)
            {
                System.Diagnostics.Debug.WriteLine("[SearchPhoto] nothing to fetch (" + items.Count + " results, all cached/no source)");
                return;
            }

            long requestId = ++_photoRequestId;
            string query = _lastQuery;
            int totalChunks = (toFetch.Count + PhotoBatchChunkSize - 1) / PhotoBatchChunkSize;
            System.Diagnostics.Debug.WriteLine("[SearchPhoto] fetching " + toFetch.Count + " ids in " +
                totalChunks + " chunk(s), query=\"" + query + "\"");

            // key -> "Title (source)" - diagnostic only, so a chunk that comes back with 0 photos
            // can be told apart in the log as "this really was 15 admin-area/wiki entries with no
            // real photo in the data" vs. "these look like real venues that SHOULD have one" -
            // see the 2026-09-10 chat: the real mapy.cz web client (poiag2_request/response.txt)
            // got 15/15 real photos for a plain "pivnice" browse, so a whole chunk coming back
            // empty is worth being able to actually see, not just count.
            var titleByKey = new Dictionary<string, string>();
            foreach (SearchResultItem item in items)
            {
                if (string.IsNullOrEmpty(item.Source)) continue;
                titleByKey[PoiPhotoBatchProtocol.Key(item.Source, item.Id)] = item.Title + " (" + item.Source + ")";
            }

            _background.Run("Search photos", () =>
            {
                for (int offset = 0; offset < toFetch.Count; offset += PhotoBatchChunkSize)
                {
                    if (requestId != _photoRequestId) break; // superseded - stop asking, drawer/card has already moved on

                    int count = Math.Min(PhotoBatchChunkSize, toFetch.Count - offset);
                    List<PoiPhotoRequestItem> chunk = toFetch.GetRange(offset, count);
                    Dictionary<string, ResolvedThumbnail> photos = SearchPhotoClient.FetchThumbnails(chunk, query);
                    System.Diagnostics.Debug.WriteLine("[SearchPhoto] chunk[" + (offset / PhotoBatchChunkSize) +
                        "] asked " + chunk.Count + " -> got " + photos.Count + " photo(s)");

                    foreach (PoiPhotoRequestItem reqItem in chunk)
                    {
                        string k = PoiPhotoBatchProtocol.Key(reqItem.Source, reqItem.Id);
                        string label;
                        titleByKey.TryGetValue(k, out label);
                        if (photos.ContainsKey(k))
                            System.Diagnostics.Debug.WriteLine("[SearchPhoto]   got photo:  " + k + " " + (label ?? "?"));
                        else
                            System.Diagnostics.Debug.WriteLine("[SearchPhoto]   no photo:   " + k + " " + (label ?? "?"));
                    }

                    Dictionary<string, ResolvedThumbnail> photosCaptured = photos; // per-iteration capture for the UI closure
                    _ui.RunOnUiThread(() =>
                    {
                        if (requestId != _photoRequestId) return; // superseded - see this method's own doc comment
                        foreach (KeyValuePair<string, ResolvedThumbnail> kv in photosCaptured)
                        {
                            _photoUrlCache[kv.Key] = kv.Value;
                            Image image;
                            if (iconsByKey.TryGetValue(kv.Key, out image))
                            {
                                SetIconUrl(image, kv.Value.Url, kv.Value.RotationDegrees);
                            }
                            else
                            {
                                // Have a real photo URL but no live Image to put it in - the row
                                // for this key wasn't part of iconsByKey at all (a real bug, not
                                // a graceful miss) - worth knowing about explicitly rather than
                                // silently doing nothing.
                                System.Diagnostics.Debug.WriteLine("[SearchPhoto]   photo for " + kv.Key +
                                    " had no matching Image in iconsByKey - not applied");
                            }
                        }
                    });
                }
            },
            ex => System.Diagnostics.Debug.WriteLine("[SearchPhoto] fetch failed - " + ex));
        }

        /// <summary>Distance from the real GPS fix when one is known, otherwise falls back to
        /// the response's own simplifiedDistance (distance from the search viewport's centre,
        /// not the user - see SearchResultItem.SimplifiedDistanceKm's own doc comment). Shared
        /// with SortResultsByDistance below so the drawer's own visual order always matches what
        /// each row's distance text actually says.</summary>
        private double DistanceKm(SearchResultItem item)
        {
            return _hasGpsFix ? MapProjection.DistanceKm(_gpsLat, _gpsLon, item.Lat, item.Lon) : item.SimplifiedDistanceKm;
        }

        /// <summary>Matches the app's existing display convention (InvariantCulture, dot decimal -
        /// see PlacePage.xaml.cs's own review-rating formatting), not the device's Czech comma.</summary>
        private string FormatDistance(SearchResultItem item)
        {
            double km = DistanceKm(item);
            if (km < 1.0) return (Math.Round(km * 1000 / 10) * 10).ToString(CultureInfo.InvariantCulture) + " m";
            return km.ToString("F1", CultureInfo.InvariantCulture) + " km";
        }

        /// <summary>Re-orders _results closest-first (explicit request, 2026-09-10) - overrides
        /// /api/search's own relevance ordering (SearchResultItem.Relevance's own doc comment
        /// used to say the UI "should not need to re-sort"; this is a deliberate exception).
        /// Called once, right after a fresh result set lands and _selectedIndex is still -1 - not
        /// from ShowDrawer itself, so re-opening the drawer from the card (same _results, some
        /// index already meaningful) can't have a tap-to-open mapping quietly shuffle underneath
        /// it. Stable relative order for ties (Sort isn't stable, but simplifiedDistance/computed
        /// GPS distance are real doubles - an exact tie is effectively never going to happen).</summary>
        private void SortResultsByDistance()
        {
            if (_results.Count < 2) return;
            _results.Sort((a, b) => DistanceKm(a).CompareTo(DistanceKm(b)));
        }

        /// <summary>MapViewState.CenterX/CenterY are normalized (0..1) Web Mercator, not real
        /// lat/lon - exact same inverse projection as MapViewTransform.GetCenterLatLon, just
        /// usable here where only the read-only IMapViewTransform (not the concrete
        /// MapViewTransform) is in hand.</summary>
        private static void CenterLatLon(MapViewState view, out double latitude, out double longitude)
        {
            longitude = view.CenterX * 360.0 - 180.0;
            latitude = Math.Asin(Math.Tanh((0.5 - view.CenterY) * 2.0 * Math.PI)) * 180.0 / Math.PI;
        }
    }
}
