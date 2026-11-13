using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Modules.Compass;
using MapyCzWpClientRT.Modules.Gps;
using MapyCzWpClientRT.Modules.Hillshade;
using MapyCzWpClientRT.Modules.Labels;
using MapyCzWpClientRT.Modules.Poi;
using MapyCzWpClientRT.Modules.Renderer;
using MapyCzWpClientRT.Modules.Route;
using MapyCzWpClientRT.Modules.Search;
using MapyCzWpClientRT.Modules.Spinner;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Pages
{
    public sealed partial class MapPage : Page, IBackPressOverride
    {
        // Field only to keep the DispatcherTimer it owns alive (a local would be eligible for
        // GC once the constructor returns, silently stopping the flush) - never read.
        private PerfFlusher _perfFlusher;

        // Kept so OnNavigatedTo can re-publish onto the SAME bus the modules below were wired to
        // in the constructor - MapPage is NavigationCacheMode="Required", so the constructor runs
        // once per app session while OnNavigatedTo fires on every return trip (see its own doc
        // comment for what it uses this for).
        private IModuleBus _bus;

        public MapPage()
        {
            InitializeComponent();

            var log = new DebugLog();
            var background = new BackgroundRunner(log);
            var ui = new PhoneDispatcher(Dispatcher);
            var bus = new ModuleBus();
            _bus = bus;
            _perfFlusher = new PerfFlusher(log);

            // Registration order matters here beyond just startup - see PHONE-APP-PLAN.md
            // "Layer bands": RendererModule must exist (and subscribe nothing itself) before
            // LabelModule subscribes to ActiveTileLabels, so LabelModule never misses a
            // publish. Band order (BaseTiles under PointLabels) is enforced separately by
            // MapView.Initialize's InsertInBandOrder, not by this list's order.
            // PHONE-HILLSHADE-PLAN.md (separate-overlay rewrite) Stage 3 - HillshadeModule
            // registered as its own module, Band=Terrain (sits directly above BaseTiles in
            // MapView's band ordering), entirely independent of RendererModule now.
            // PHONE-POI-PLAN Stage 3 - PoiModule registered as its own module, Band=PoiIcons
            // (upright sibling canvas, see that module's own doc comment), independent of every
            // other module - it only reads the live view + the network/disk POI caches.
            // SearchPinsModule (PHONE-SEARCH-UI-PLAN.md) - map-space pins for Controls/
            // SearchPanel's drawer/card, driven entirely over the bus (SearchResultsChanged/
            // SearchSelectionChanged/SearchCleared); Band=Markers, so it draws over POI icons.
            // RouteModule (PHONE-ROUTE-BACKEND-PLAN.md step 6) - the planned-route line, driven
            // entirely over the bus (PlanRouteRequested/SelectRouteAlternativeRequested/
            // RoutePlanCleared); Band=MapOverlay, so it draws under labels/POI icons/markers.
            var modules = new IMapModule[] { new RendererModule(), new HillshadeModule(), new LabelModule(), new PoiModule(), new GpsSmoothingModule(), new GpsMarkerModule(), new CompassModule(), new GpsButtonModule(), new SpinnerModule(), new SearchPinsModule(), new RouteModule() };
            Map.Initialize(modules, log, background, ui, bus);

            // Reopen wherever the user last left the map (MapView persists this on a debounce
            // and on suspend - see its SaveViewState). Falls back to ViewStateSettings' own
            // country-overview default on a first run. This runs ONCE per app session, not once
            // per navigation, because MapPage is NavigationCacheMode="Required" - coming back
            // from SettingsPage/PlacePage reuses this same instance and never re-centers, which
            // is exactly what fixed the old "go back and the map jumps to the spawn point" bug.
            double startLat, startLon;
            int startZoom;
            ViewStateSettings.Load(out startLat, out startLon, out startZoom);
            Map.CenterOnGps(startLat, startLon, startZoom);
        }

        /// <summary>IBackPressOverride - PHONE-SEARCH-UI-PLAN.md's search-panel unwinding (and
        /// closing the hamburger menu) get first refusal on the hardware back button, before
        /// App's own Frame.GoBack()-or-do-nothing-on-root default. See MapView.TryHandleBackPress
        /// for the actual priority order.</summary>
        public bool TryHandleBackPress()
        {
            return Map.TryHandleBackPress();
        }

        /// <summary>Fires on EVERY return to this page (fresh app launch and every cached
        /// GoBack() alike, unlike the constructor above - see PHONE-ROUTE-UI-PLAN.md screen 2's
        /// "Jet touto trasou" flow). Platform.PendingRoutePlan is how a plan RoutePlanPage already
        /// fetched gets here - see that class's own doc comment for why a navigation parameter
        /// doesn't work for a NavigationCacheMode="Required" page.</summary>
        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            if (PendingRoutePlan.HasPlan)
            {
                var plan = PendingRoutePlan.Plan;
                int index = PendingRoutePlan.AlternativeIndex;
                int criterion = PendingRoutePlan.Criterion;
                PendingRoutePlan.Clear();

                // Real on-device bug: a search result's card (from PlacePage's own "Trasa"
                // launch point) was still showing, opaque background and all, UNDER the new
                // route line/NavigationPanel - nothing had ever told SearchPanel the search was
                // over. See MapView.ClearSearch's own doc comment.
                Map.ClearSearch();

                _bus.Publish(new RoutePlanAdopted { Plan = plan, AlternativeIndex = index, Criterion = criterion });
            }
        }
    }
}
