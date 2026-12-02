using System;
using Windows.UI.Popups;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Modules.Compass;
using MapyCzWpClientRT.Modules.Vehicle;
using MapyCzWpClientRT.Modules.Gps;
using MapyCzWpClientRT.Modules.Poi;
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

        /// <summary>Moves the map (a <c>mapyczrt:map</c> link).</summary>
        public void CenterOn(double latitude, double longitude, int zoom)
        {
            Map.CenterOnGps(latitude, longitude, zoom);
        }

        public MapPage()
        {
            InitializeComponent();

            var log = new DebugLog();
            var background = new BackgroundRunner(log);
            var ui = new PhoneDispatcher(Dispatcher);
            var bus = new ModuleBus();
            _bus = bus;
            _perfFlusher = new PerfFlusher(log);
            // A finished or cancelled route is no longer something to resume.
            bus.Subscribe<RoutePlanCleared>(_ => { var ignored = ActiveRouteStore.ClearAsync(); });

            // The map's picture is MapView's own MapSurface (the 3D renderer); modules only add behaviour and chrome on top
            // of it, talking over the bus.
            var modules = new IMapModule[]
            {
                new GpsSmoothingModule(), new GpsMarkerModule(), new CompassModule(), new CompassCalibrationModule(), new GpsButtonModule(), new SpinnerModule(),
                new PoiTapModule(), new SearchPinsModule(), new RouteModule(), new NavigationVehicleModule(), new MapyCzWpClientRT.Modules.Sharing.SharingModule(),
            };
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
            Map.RestoreCamera();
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

                var savedRoute = ActiveRouteStore.SaveAsync(plan, index, criterion);
                _routeResumeChecked = true;
                _bus.Publish(new RoutePlanAdopted { Plan = plan, AlternativeIndex = index, Criterion = criterion });
            }
            else if (!_routeResumeChecked)
            {
                _routeResumeChecked = true;
                var ignored = OfferRouteResumeAsync();
            }
        }

        // Once per app launch: a route saved by the previous run is offered back.
        private static bool _routeResumeChecked;

        private async System.Threading.Tasks.Task OfferRouteResumeAsync()
        {
            ActiveRouteStore.SavedRoute route = await ActiveRouteStore.LoadAsync();
            if (route == null) return;

            var dialog = new MessageDialog(
                Loc.S("Route_ResumeText", "Při posledním spuštění jste navigovali. Pokračovat v trase?"),
                Loc.S("Route_ResumeTitle", "Pokračovat v navigaci"));
            var yes = new UICommand(Loc.S("Route_ResumeYes", "Pokračovat"));
            var no = new UICommand(Loc.S("Route_ResumeNo", "Zrušit trasu"));
            dialog.Commands.Add(yes);
            dialog.Commands.Add(no);
            dialog.DefaultCommandIndex = 0;
            dialog.CancelCommandIndex = 1;

            IUICommand result = await dialog.ShowAsync();
            if (result == yes)
            {
                Map.ClearSearch();
                _bus.Publish(new RoutePlanAdopted { Plan = route.Plan, AlternativeIndex = route.AlternativeIndex, Criterion = route.Criterion });
            }
            else
            {
                await ActiveRouteStore.ClearAsync();
            }
        }
    }
}
