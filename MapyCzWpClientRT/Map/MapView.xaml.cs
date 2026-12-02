using System;
using System.Collections.Generic;
using Windows.Foundation;
using Windows.Graphics.Display;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using MapyCzWpClientRT.Core;

namespace MapyCzWpClientRT.Map
{
    /// <summary>
    /// Owns pan/zoom input and the per-band Canvas stack; fans out view changes to ModuleHost.
    /// Deliberately dumb about what's actually rendered - see the XAML comment.
    /// </summary>
    public sealed partial class MapView : UserControl
    {
        private readonly MapViewTransform _transform = new MapViewTransform();
        private ModuleHost _host;
        private readonly List<Tuple<MapLayerBand, UIElement>> _bandVisuals = new List<Tuple<MapLayerBand, UIElement>>();
        private double _displayScale = 1.0;

        // ---- navigation follow modes (2026-09-12 user request) -------------------------------

        /// <summary>How the map's rotation is being driven.</summary>
        private enum RotationMode
        {
            /// <summary>Fixed north-up. The app's behaviour outside navigation.</summary>
            NorthUp,
            /// <summary>Rotating so the route ahead points up the screen.</summary>
            FollowPath,
            /// <summary>The user rotated by hand; leave it exactly where they put it until they
            /// tap the compass.</summary>
            Manual,
        }

        private RotationMode _rotationMode = RotationMode.NorthUp;

        /// <summary>Which non-Manual mode to return to when the compass is tapped out of Manual -
        /// the user's own choice when asked: "whichever mode was active before".</summary>
        private RotationMode _lastAutoRotationMode = RotationMode.NorthUp;

        /// <summary>Keep re-centring the map on each new fix. Armed when a route is adopted and by
        /// the GPS button; disarmed by a manual PAN (not by zoom - explicitly asked for).</summary>
        private bool _followGps;

        private bool _haveFix;

        /// <summary>The position the viewport follows. Fed by GpsSmoothedPositionChanged, NOT by
        /// the raw fix - following the raw fix would step the whole map twice a second, which is
        /// far more obvious than the marker doing it (PHONE-GPS-SMOOTHING-PLAN.md). Seeded from
        /// the first raw fix so following still works if no smoothed position ever arrives.</summary>
        private double _followLat, _followLon;

        /// <summary>Don't re-rotate for anything smaller than this, so GPS jitter and the
        /// wander of a decimated polyline don't make the map twitch continuously. The user's
        /// number ("only if the wanted rotation is different by at least 5d").</summary>
        private const double RotationFollowThresholdDegrees = 5.0;

        /// <summary>Maximum rotation speed while following the path. Before smoothing, rotation
        /// SNAPPED the whole 5+ degrees the instant the threshold was crossed, which was tolerable
        /// next to a viewport that was stepping anyway; next to a gliding one it is the only thing
        /// left that jumps. Slewing at a bounded rate turns it into a turn the eye can follow.
        /// Fast enough to complete a 90-degree junction turn in about a second.</summary>
        private const double RotationSlewDegreesPerSecond = 90.0;

        /// <summary>Target heading for the slew, and whether one is pending. Set when
        /// RouteProgressChanged reports a bearing past the threshold; consumed a little at a time
        /// by StepRotationSlew on each smoothed position.</summary>
        private double _rotationTargetDegrees;
        private bool _rotationSlewActive;
        private double _lastSlewSeconds;
        private readonly System.Diagnostics.Stopwatch _slewClock = System.Diagnostics.Stopwatch.StartNew();

        /// <summary>Where down the VISIBLE map the user's position sits while following. Their
        /// own refinement: "2/3 lower down, but it needs to make sure its 2/3 of the visible
        /// viewport, not counting the part thats overlaid into the calculation" - so this is a
        /// fraction of the gap between the top bar and whatever bottom panel is showing, not of
        /// the raw viewport.</summary>
        private const double FollowAnchorFraction = 2.0 / 3.0;

        /// <summary>While navigating with the map turning to the route (FollowPath) in the 3D view, the camera tilts to this (degrees below the
        /// horizon) so the road ahead is seen in perspective, as in Google Maps or the mapy.cz app; the tilt before it comes back when
        /// navigation ends. The user's own tilt gesture still overrides it.</summary>
        private const double NavigationPitchDegrees = 62.0;
        private const double PitchAnimationSeconds = 0.6;

        private bool _navPitchActive;
        private double _pitchBeforeNavigation;
        private DispatcherTimer _pitchTimer;
        private double _pitchFrom, _pitchTo, _pitchElapsed;

        /// <summary>Height in DIPs of the bottom panel currently covering the map, mirrored here
        /// from BottomPanelHeightChanged so the follow anchor can exclude it.</summary>
        private double _bottomObscuredHeightDips;

        /// <summary>PHONE-POI-PLAN Stage 4 - every registered module that also implements
        /// IMapTapTarget, sorted by descending TapPriority once at Initialize (module list is
        /// fixed for the page's lifetime, so this never needs re-sorting). Walked by
        /// RootGrid_Tapped; the first target whose TryHandleTap returns true wins.</summary>
        private readonly List<IMapTapTarget> _tapTargets = new List<IMapTapTarget>();

        /// <summary>Discrete-step pinch-zoom (user's explicit choice over smooth/continuous
        /// fractional zoom - see br4-research/PHONE-ROTATION-PLAN.md's Stage 5 notes). Tracks
        /// the CUMULATIVE scale ratio since the last discrete zoom step (reset to 1.0 at gesture
        /// start and after every step) rather than e.Cumulative.Scale directly, so a pinch that
        /// crosses several thresholds in one continuous gesture steps the zoom level more than
        /// once, each against a freshly-reset baseline - matching how a real "one zoom level per
        /// ~25% pinch distance change" feels, rather than only ever firing once per gesture.</summary>
        private double _pinchScaleAccumulator = 1.0;
        private const double PinchZoomInThreshold = 1.25;
        private const double PinchZoomOutThreshold = 1.0 / PinchZoomInThreshold;

        private MapSurface _surface;
        private IModuleBus _bus;

        public MapView()
        {
            InitializeComponent();

            // Localization: no-ops entirely on a Czech device (the XAML literals above already
            // ARE the Czech UI) and swaps in English otherwise - see Platform/Loc.cs for why this
            // is done here rather than with x:Uid.
            Platform.Loc.ApplyText(SearchHintText, "MapView_SearchHint");
            MenuMyMapsText.Text = Platform.Loc.S("MapView_MenuMyMaps", "Moje Mapy");
            Platform.Loc.ApplyText(MenuBackpackText, "MapView_MenuBackpack");
            Platform.Loc.ApplyText(MenuSettingsText, "MapView_MenuSettings");

            Loaded += MapView_Loaded;
            Unloaded += MapView_Unloaded;
            SizeChanged += (s, e) =>
            {
                UpdateViewportMetrics();
                NotifyViewChanged();
            };
            UpdateViewportMetrics();

            _viewStateSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ViewStateSaveDebounceMs) };
            _viewStateSaveTimer.Tick += (s, e) =>
            {
                _viewStateSaveTimer.Stop();
                SaveViewState();
            };
        }

        // Debounced rather than saved on every view change: NotifyViewChanged fires continuously
        // throughout a pan/pinch gesture, and there's no reason to hit LocalSettings for every
        // intermediate frame when only where the gesture ENDS is worth remembering.
        private const double ViewStateSaveDebounceMs = 1000;
        private readonly DispatcherTimer _viewStateSaveTimer;

        /// <summary>Persists the current center+zoom (see Core/ViewStateSettings.cs) so the next
        /// launch reopens here. Called from two places on purpose: the debounce timer, which
        /// catches every ordinary pan/zoom and so survives even a hard kill or crash (nothing
        /// guarantees a suspend callback in those cases), and the Suspending handler, which
        /// catches the one case the debounce misses - panning and immediately backgrounding the
        /// app inside the debounce window. Both funnel here so there's a single definition of
        /// what "the saved view" means.</summary>
        private void SaveViewState()
        {
            if (!PersistViewState) return;
            try
            {
                double latitude, longitude;
                _transform.GetCenterLatLon(out latitude, out longitude);
                ViewStateSettings.Save(latitude, longitude, _transform.Current.Zoom);
                if (_surface != null) ViewStateSettings.SaveCamera(_surface.Is3D, _surface.PitchDegrees, _transform.Current.RotationDegrees);
            }
            catch
            {
                // Persisting where the map was looking is a convenience, never worth taking the
                // app down over - the next launch just falls back to the default view.
            }
        }

        private void MapView_Loaded(object sender, RoutedEventArgs e)
        {
            var displayInformation = DisplayInformation.GetForCurrentView();
            _displayScale = Math.Max(1.0, displayInformation.RawPixelsPerViewPixel);
            displayInformation.DpiChanged += DisplayInformation_DpiChanged;
            ApplyDisplayScale();
            UpdateViewportMetrics();
            NotifyViewChanged();
            if (_surface != null) _surface.Resume();
        }

        private void MapView_Unloaded(object sender, RoutedEventArgs e)
        {
            if (_surface != null) _surface.Pause();
            try
            {
                DisplayInformation.GetForCurrentView().DpiChanged -= DisplayInformation_DpiChanged;
            }
            catch
            {
                // Ignore teardown races if the view is already gone.
            }
        }

        private void DisplayInformation_DpiChanged(DisplayInformation sender, object args)
        {
            _displayScale = Math.Max(1.0, sender.RawPixelsPerViewPixel);
            ApplyDisplayScale();
            UpdateViewportMetrics();
            NotifyViewChanged();
        }

        private void ApplyDisplayScale()
        {
            BandRoot.RenderTransform = new ScaleTransform
            {
                ScaleX = 1.0 / _displayScale,
                ScaleY = 1.0 / _displayScale,
            };
            // Publish it onto the transform too, so modules can convert DIP-valued things (panel
            // heights off XAML layout) into the physical-pixel space they work in - see
            // MapViewState.DisplayScale.
            _transform.SetDisplayScale(_displayScale);
        }

        private void UpdateViewportMetrics()
        {
            _transform.SetViewportSize(ActualWidth * _displayScale, ActualHeight * _displayScale);
        }

        // ---- navigation follow (2026-09-12) ---------------------------------------------------

        /// <summary>Screen Y (physical pixels) the followed fix should sit at. TopBar and the
        /// bottom panel BOTH overlay the map - TopBar is VerticalAlignment="Top" inside the same
        /// RootGrid that BandRoot fills, so the map really does extend underneath both - and the
        /// user asked for two-thirds of what is actually VISIBLE, not of the raw viewport.</summary>
        private double FollowAnchorScreenY()
        {
            double viewportHeight = _transform.Current.ViewportHeight;
            double topInset = TopBar != null && TopBar.Visibility == Visibility.Visible
                ? TopBar.Height * _displayScale : 0;
            double bottomInset = _bottomObscuredHeightDips * _displayScale;

            double visible = viewportHeight - topInset - bottomInset;
            // Degenerate layout (panel taller than the screen, viewport not measured yet) - fall
            // back to the plain centre rather than producing an off-screen anchor.
            if (visible <= 0) return viewportHeight / 2.0;
            return topInset + visible * FollowAnchorFraction;
        }

        /// <summary>Tilts into the navigation view when the map is following the route in 3D, and back out when it no longer is.</summary>
        private void UpdateNavigationPitch()
        {
            if (_surface == null) return;
            bool navigating = _rotationMode == RotationMode.FollowPath || (_rotationMode == RotationMode.Manual && _lastAutoRotationMode == RotationMode.FollowPath);
            bool want = _surface.Is3D && navigating;
            if (want == _navPitchActive) return;
            _navPitchActive = want;
            if (want)
            {
                _pitchBeforeNavigation = _surface.PitchDegrees;
                AnimatePitchTo(Math.Min(Terrain3D.TerrainCameraState.MaxPitch, NavigationPitchDegrees));
            }
            else
            {
                AnimatePitchTo(_pitchBeforeNavigation);
            }
        }

        private void AnimatePitchTo(double target)
        {
            _pitchFrom = _surface.PitchDegrees;
            _pitchTo = target;
            _pitchElapsed = 0;
            if (_pitchTimer == null)
            {
                _pitchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
                _pitchTimer.Tick += (s, e) =>
                {
                    _pitchElapsed += _pitchTimer.Interval.TotalSeconds;
                    double t = Math.Min(1.0, _pitchElapsed / PitchAnimationSeconds);
                    double eased = t * t * (3 - 2 * t);
                    _surface.PitchDegrees = _pitchFrom + (_pitchTo - _pitchFrom) * eased;
                    _surface.MarkActive();
                    NotifyViewChanged();
                    if (t >= 1.0) _pitchTimer.Stop();
                };
            }
            _pitchTimer.Start();
        }

        private void ApplyFollowGps(double latitude, double longitude)
        {
            _transform.CenterOnGpsAtScreenPoint(latitude, longitude, _transform.Current.Zoom,
                _transform.Current.ViewportWidth / 2.0, FollowAnchorScreenY());
            NotifyViewChanged();
        }

        /// <summary>Rotate so the route ahead points UP the screen. RotationDegrees turns the map
        /// content clockwise (see CompassModule's own derivation), so pointing a bearing of B
        /// upward needs -B. Below the threshold nothing is even aimed at, which is what keeps the
        /// map from twitching on every fix.
        ///
        /// This only sets the TARGET; StepRotationSlew walks towards it - see
        /// RotationSlewDegreesPerSecond.</summary>
        private void ApplyFollowBearing(double bearingDegrees)
        {
            double desired = NormalizeDegrees(-bearingDegrees);
            double reference = _rotationSlewActive ? _rotationTargetDegrees : _transform.Current.RotationDegrees;

            // Compared against the target already being slewed towards, not against the current
            // angle: mid-slew the current angle is by definition several degrees away from where
            // it is heading, so measuring from it would re-trigger on the machine's own motion.
            if (Math.Abs(NormalizeSignedDegrees(desired - reference)) < RotationFollowThresholdDegrees) return;

            _rotationTargetDegrees = desired;
            _rotationSlewActive = true;
            _lastSlewSeconds = _slewClock.Elapsed.TotalSeconds;
        }

        /// <summary>Moves the map's rotation towards _rotationTargetDegrees by at most
        /// RotationSlewDegreesPerSecond, and reports whether it changed anything. Driven from the
        /// smoothed-position stream rather than a timer of its own - that stream already ticks at
        /// the right rate whenever the user is moving, and there is nothing to slew when they are
        /// not.</summary>
        private bool StepRotationSlew()
        {
            if (!_rotationSlewActive) return false;

            double now = _slewClock.Elapsed.TotalSeconds;
            double elapsed = now - _lastSlewSeconds;
            _lastSlewSeconds = now;
            if (elapsed <= 0) return false;

            double current = _transform.Current.RotationDegrees;
            // Signed, so the map always turns the SHORT way round - without this a target of 5
            // from a current of 355 would take the 350-degree route.
            double remaining = NormalizeSignedDegrees(_rotationTargetDegrees - current);
            double maxStep = RotationSlewDegreesPerSecond * elapsed;

            if (Math.Abs(remaining) <= maxStep)
            {
                _transform.SetRotation(_rotationTargetDegrees);
                _rotationSlewActive = false;
            }
            else
            {
                _transform.SetRotation(NormalizeDegrees(current + (remaining > 0 ? maxStep : -maxStep)));
            }
            return true;
        }

        /// <summary>One place where both halves of the follow are applied, so a tick that moves
        /// the centre AND turns the map costs a single NotifyViewChanged rather than two. That
        /// matters more than it looks: every NotifyViewChanged fans OnViewChanged out to every
        /// registered module, and this now runs several times a second.</summary>
        private void ApplyFollowStep()
        {
            bool rotated = _rotationMode == RotationMode.FollowPath && StepRotationSlew();
            if (_followGps && _haveFix)
            {
                // Re-anchors the centre after any rotation too: turning moves where the followed
                // point lands on screen, because the anchor is deliberately NOT the rotation pivot
                // (the viewport centre is).
                _transform.CenterOnGpsAtScreenPoint(_followLat, _followLon, _transform.Current.Zoom,
                    _transform.Current.ViewportWidth / 2.0, FollowAnchorScreenY());
                NotifyViewChanged();
            }
            else if (rotated)
            {
                NotifyViewChanged();
            }
        }

        /// <summary>Compass tap. From an auto mode it flips north-up &lt;-&gt; follow-path; from
        /// Manual it restores whichever auto mode was last in effect, per the user's own choice.
        /// Follow-path is only offered while a route is actually active - without one there is no
        /// bearing to follow, so the tap just means "north up".</summary>
        private void CycleRotationMode()
        {
            bool routeActive = _rotationMode == RotationMode.FollowPath ||
                               _lastAutoRotationMode == RotationMode.FollowPath;

            if (_rotationMode == RotationMode.Manual)
            {
                _rotationMode = _lastAutoRotationMode;
            }
            else if (_rotationMode == RotationMode.FollowPath)
            {
                _rotationMode = RotationMode.NorthUp;
                _lastAutoRotationMode = RotationMode.NorthUp;
            }
            else
            {
                _rotationMode = routeActive ? RotationMode.FollowPath : RotationMode.NorthUp;
                _lastAutoRotationMode = _rotationMode;
            }

            UpdateNavigationPitch();
            if (_rotationMode == RotationMode.NorthUp)
            {
                // An explicit "north up" tap snaps - the user asked for north and should get it,
                // not watch the map creep there. Any slew in progress is abandoned, or it would
                // immediately turn the map back off north.
                _rotationSlewActive = false;
                _transform.ResetRotation();
                if (_followGps && _haveFix) ApplyFollowGps(_followLat, _followLon);
                else NotifyViewChanged();
            }
            // FollowPath aims itself on the next RouteProgressChanged, so there is nothing to do
            // here for it.
        }

        private static double NormalizeDegrees(double degrees)
        {
            double d = degrees % 360.0;
            return d < 0 ? d + 360.0 : d;
        }

        /// <summary>Wraps to (-180, 180] so "how far apart are these two headings" is the SHORT
        /// way round - without this, 359 vs 1 degrees reads as a 358-degree difference and would
        /// sail past the 5-degree threshold on every fix.</summary>
        private static double NormalizeSignedDegrees(double degrees)
        {
            double d = NormalizeDegrees(degrees);
            return d > 180.0 ? d - 360.0 : d;
        }

        /// <summary>Wires up the module host and registers every module, in order - called once
        /// by MapPage before this control is shown. Not done in the constructor because module
        /// registration needs a fully-built IModuleContext (log/background/dispatcher), which
        /// only exists once this control (and its Dispatcher) is actually in the tree.</summary>
        /// <summary>Whether this map remembers where it was (the saved view the main map reopens at). On for the main map; a page that shows the map for something else
        /// (the stop map of a station) sets it false BEFORE <see cref="Initialize"/>, or its view would become the main map's next start position.</summary>
        public bool PersistViewState { get; set; } = true;

        public void Initialize(IEnumerable<IMapModule> modules, ILog log, IBackgroundRunner background, IDispatcher ui, IModuleBus bus)
        {
            _bus = bus;

            // See SaveViewState's doc comment for why persistence is BOTH debounced-on-change and flushed on suspend. Subscribed for the app's lifetime deliberately, with no
            // matching unsubscribe: MapPage is NavigationCacheMode="Required" behind a CacheSize=1 Frame, so exactly one persisting MapView instance exists per app session and
            // it outlives every navigation away from the map. A non-persisting view (the stop map) must not subscribe at all - the static event would keep every one of them alive.
            if (PersistViewState)
            {
                Application.Current.Suspending += (s, e) =>
                {
                    var deferral = e.SuspendingOperation.GetDeferral();
                    try { SaveViewState(); }
                    finally { deferral.Complete(); }
                };
            }
            // The map's picture. Created here (not in the constructor) because it needs the bus; it starts drawing in Loaded.
            _surface = new MapSurface(ScenePanel, _transform, Dispatcher, bus);
            var context = new ModuleContext(_surface, _transform, background, ui, log, bus);
            _host = new ModuleHost(context);
            Layers.StyleSelected += Layers_StyleSelected;
            Layers.Mode3DChanged += on3D => { _surface.Is3D = on3D; UpdateNavigationPitch(); _surface.MarkActive(); NotifyViewChanged(); };

            // MapView owns _transform (the only mutable IMapViewTransform instance) - see
            // ResetRotationRequested's doc comment for why this is a Bus subscription rather
            // than some module holding a direct reference to _transform.
            bus.Subscribe<ResetRotationRequested>(_ =>
            {
                _transform.ResetRotation();
                NotifyViewChanged();
            });

            // Same ask-don't-do shape as ResetRotationRequested above: GpsButtonModule knows
            // WHERE the user is (it caches GpsFixChanged), this owns the transform that can
            // actually go there. Zoom is left alone deliberately - "center on me" should not
            // also throw away the zoom level the user chose.
            bus.Subscribe<CenterOnGpsRequested>(msg =>
            {
                // An explicit "centre on me" tap also RE-ARMS auto-follow, which is how the user
                // gets back to it after panning away (their own spec: "when user goes and manually
                // moves the viewport, it should stop moving the viewport, until user clicks the
                // center button, then it should start auto centering again").
                _followGps = true;
                _followLat = msg.Latitude;
                _followLon = msg.Longitude;
                ApplyFollowGps(msg.Latitude, msg.Longitude);
            });

            // A place the user looked up: move there and STAY. Follow-GPS is switched off - leaving it armed (as the GPS button's message does) made the
            // next fix drag the map back to the user's own position a split second after the place appeared.
            bus.Subscribe<CenterMapRequested>(msg =>
            {
                _followGps = false;
                ApplyFollowGps(msg.Latitude, msg.Longitude);
            });

            // Auto-follow while navigating. All of these only ACT when a mode is armed, so they
            // are inert outside navigation.
            //
            // The RAW fix only seeds the follow position and arms _haveFix; it deliberately does
            // NOT move the viewport, because at the poll rate that is a visible step twice a
            // second. GpsSmoothedPositionChanged below does the actual following.
            bus.Subscribe<GpsFixChanged>(msg =>
            {
                if (!msg.HasFix) return;
                if (!_haveFix)
                {
                    _followLat = msg.Latitude;
                    _followLon = msg.Longitude;
                    _haveFix = true;
                    if (_followGps) ApplyFollowStep();
                    return;
                }
                _haveFix = true;
            });

            // The smoothed stream is what actually drives both halves of the follow, and it is
            // also the rotation slew's clock - see ApplyFollowStep.
            bus.Subscribe<GpsSmoothedPositionChanged>(msg =>
            {
                _followLat = msg.Latitude;
                _followLon = msg.Longitude;
                _haveFix = true;
                ApplyFollowStep();
            });

            bus.Subscribe<RouteProgressChanged>(msg =>
            {
                if (_rotationMode != RotationMode.FollowPath) return;
                if (double.IsNaN(msg.BearingAheadDegrees)) return; // nothing ahead - hold current
                ApplyFollowBearing(msg.BearingAheadDegrees);
            });

            // A route starting arms both follows; clearing it disarms them and restores north-up,
            // so the map doesn't stay stuck at a navigation heading after the route is gone.
            bus.Subscribe<RoutePlanAdopted>(_ =>
            {
                _followGps = true;
                _rotationMode = RotationMode.FollowPath;
                _lastAutoRotationMode = RotationMode.FollowPath;
                UpdateNavigationPitch();
                if (_haveFix) ApplyFollowGps(_followLat, _followLon);
            });

            bus.Subscribe<RoutePlanCleared>(_ =>
            {
                _followGps = false;
                _rotationMode = RotationMode.NorthUp;
                _lastAutoRotationMode = RotationMode.NorthUp;
                _rotationSlewActive = false;
                _transform.ResetRotation();
                UpdateNavigationPitch();
                NotifyViewChanged();
            });

            // Compass tap - see CycleRotationModeRequested.
            bus.Subscribe<CycleRotationModeRequested>(_ => CycleRotationMode());

            // Mirrored so the follow anchor can exclude the covered strip - see
            // FollowAnchorFraction.
            bus.Subscribe<BottomPanelHeightChanged>(msg =>
            {
                _bottomObscuredHeightDips = msg.Height;
                if (_followGps && _haveFix) ApplyFollowGps(_followLat, _followLon);
            });

            // PHONE-POI-PLAN follow-on - PoiModule (and its chooser popup) only ever publishes
            // the portable id+title (see OpenPlaceRequested's own doc comment for why); this is
            // the one place that turns that into a real Frame navigation, same as
            // MenuSettings_Tapped/MenuSpike_Tapped below do for their own targets, just reached
            // via the Bus instead of a click handler since PoiModule has no UI element of its
            // own to hang a click on.
            bus.Subscribe<OpenPlaceRequested>(msg =>
            {
                TryNavigate(typeof(MapyCzWpClientRT.Pages.PlacePage),
                    new MapyCzWpClientRT.Pages.PlaceNavigationArgs { PoiId = msg.PoiId, Title = msg.Title, Source = msg.Source, Lat = msg.Lat, Lon = msg.Lon });
            });

            foreach (var module in modules)
            {
                _host.Register(module);

                var overlay = module as IMapOverlay;
                if (overlay != null)
                {
                    var visual = overlay.CreateLayerVisual() as UIElement;
                    if (visual != null) InsertInBandOrder(overlay.Band, visual);
                }

                var tapTarget = module as IMapTapTarget;
                if (tapTarget != null) _tapTargets.Add(tapTarget);
            }
            _tapTargets.Sort((a, b) => b.TapPriority.CompareTo(a.TapPriority));

            // PHONE-SEARCH-UI-PLAN.md - SearchPanel isn't a module (it has no map-space
            // content of its own yet - SearchPinsModule comes later), so it's wired directly
            // here rather than through ModuleHost.Register. _transform doubles as the
            // IMapViewTransform it needs (same instance every module's IModuleContext.View
            // already exposes read-only).
            SearchPanel.Initialize(bus, background, ui, _transform);

            // PHONE-ROUTE-UI-PLAN.md screen 3b - same non-module wiring shape as SearchPanel
            // above (no map-space content of its own, driven entirely over the bus).
            NavigationPanel.Initialize(bus);
            MyMapsPanel.Initialize(bus, type => TryNavigate(type));

            SearchPanel.QueryTextShouldChange += text =>
            {
                _syncingSearchBoxFromPanel = true;
                try { SearchBox.Text = text; SearchBox.Select(text.Length, 0); }
                finally { _syncingSearchBoxFromPanel = false; }
                SearchHintText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
                SearchClearButton.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
            };
        }

        /// <summary>Puts the camera back the way it was left: the 3D switch, the tilt and the map rotation (see ViewStateSettings). The main map page calls
        /// this once at start; the stop map keeps its flat north-up view.</summary>
        public void RestoreCamera()
        {
            bool is3D;
            double pitch, rotation;
            ViewStateSettings.LoadCamera(out is3D, out pitch, out rotation);
            _surface.Is3D = is3D;
            _surface.PitchDegrees = Math.Max(Terrain3D.TerrainCameraState.MinPitch, Math.Min(Terrain3D.TerrainCameraState.MaxPitch, pitch));
            Layers.Is3D = is3D;
            _transform.SetRotation(rotation);
            NotifyViewChanged();
        }

        public void CenterOnGps(double latitude, double longitude, int zoom)
        {
            _transform.CenterOnGps(latitude, longitude, zoom);
            NotifyViewChanged();
        }

        /// <summary>MapPage's IBackPressOverride delegates here - PHONE-SEARCH-UI-PLAN.md's
        /// card -&gt; drawer -&gt; idle unwinding takes priority over MenuOverlay (a search flow
        /// mid-way through is more "in progress" than a closed-by-default hamburger menu), which
        /// itself takes priority over falling through to App's normal GoBack()-or-do-nothing.</summary>
        public bool TryHandleBackPress()
        {
            if (MyMapsPanel.TryHandleBackPress()) return true;
            if (SearchPanel.TryHandleBackPress()) return true;
            if (MenuOverlay.Visibility == Visibility.Visible)
            {
                MenuOverlay.Visibility = Visibility.Collapsed;
                return true;
            }
            return false;
        }

        private bool _chromeVisible = true;

        /// <summary>StopMapPage's own reduced-chrome map view (TRANSIT-UI-PLAN.md Screen 2) -
        /// hides TopBar (search field/hamburger) and the zoom buttons, neither of which apply to
        /// a fixed, non-interactive-menu station view (StopMapPage draws its own slim back-
        /// button bar instead). Defaults true - every existing MapPage caller keeps its full
        /// chrome unless it explicitly opts out. Setting this false also force-closes
        /// MenuOverlay if it happened to be open (the hamburger that opens it is itself hidden,
        /// so there'd be no way to close it again otherwise).</summary>
        public bool ChromeVisible
        {
            get { return _chromeVisible; }
            set
            {
                _chromeVisible = value;
                Visibility visibility = value ? Visibility.Visible : Visibility.Collapsed;
                TopBar.Visibility = visibility;
                ZoomButtonsPanel.Visibility = visibility;
                Layers.Visibility = visibility;
                if (!value)
                {
                    MenuOverlay.Visibility = Visibility.Collapsed;
                    // No search TextBox to drive it once TopBar is hidden. The panel talks over the bus it only gets in Initialize: a page that hides the chrome BEFORE
                    // initialising the map (StopMapPage) would otherwise throw a NullReferenceException out of its own navigation. A panel never initialised has nothing to clear.
                    if (_bus != null) SearchPanel.Clear();
                }
            }
        }

        private void InsertInBandOrder(MapLayerBand band, UIElement visual)
        {
            int insertAt = 0;
            for (int i = 0; i < _bandVisuals.Count; i++)
            {
                if (_bandVisuals[i].Item1 > band) break;
                insertAt = i + 1;
            }
            _bandVisuals.Insert(insertAt, Tuple.Create(band, visual));
            BandRoot.Children.Insert(insertAt, visual);
        }

        // ---- tilt (3D mode) ----
        // With two fingers a gesture is either a TILT (both fingers move up/down together) or a pinch/twist. It is decided once, from the first clear
        // movement, and kept for the rest of the gesture, so a sloppy pinch cannot tilt and a tilt cannot zoom. Fingers up = tilt toward the horizon
        // (lower pitch), like pushing the map away. Straight down (2D mode) there is nothing to tilt.
        private enum TwoFingerMode { Undecided, Tilt, PinchTwist }
        private TwoFingerMode _twoFingerMode = TwoFingerMode.Undecided;
        private double _gestureDy, _gestureTwist, _gestureSpread;
        private int _touchCount;
        private const double TiltStartDips = 14.0, TiltDegreesPerDip = 0.25;

        private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            _touchCount++;
            if (_touchCount == 2) { _twoFingerMode = TwoFingerMode.Undecided; _gestureDy = _gestureTwist = _gestureSpread = 0; }
        }

        private void RootGrid_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_touchCount > 0) _touchCount--;
        }

        private void RootGrid_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
        {
            _touchCount = 0;            // safety net in case a pointer-up was swallowed
            _twoFingerMode = TwoFingerMode.Undecided;
        }

        /// <summary>Handles a two-finger frame in 3D mode. True = consumed (undecided, or a tilt): nothing else may move the map this frame.</summary>
        private bool HandleTilt(ManipulationDeltaRoutedEventArgs e)
        {
            if (_surface == null || !_surface.Is3D || _touchCount < 2) return false;

            if (_twoFingerMode == TwoFingerMode.Undecided)
            {
                _gestureDy += e.Delta.Translation.Y;
                _gestureTwist += e.Delta.Rotation;
                _gestureSpread += Math.Log(Math.Max(0.01, e.Delta.Scale));
                if (Math.Abs(_gestureTwist) > 4.0 || Math.Abs(_gestureSpread) > 0.06) _twoFingerMode = TwoFingerMode.PinchTwist;
                else if (Math.Abs(_gestureDy) > TiltStartDips) _twoFingerMode = TwoFingerMode.Tilt;
                return true;        // nothing moves until decided (a few frames)
            }
            if (_twoFingerMode != TwoFingerMode.Tilt) return false;

            if (_pitchTimer != null) _pitchTimer.Stop();
            double pitch = _surface.PitchDegrees + e.Delta.Translation.Y * TiltDegreesPerDip;
            _surface.PitchDegrees = Math.Max(Terrain3D.TerrainCameraState.MinPitch, Math.Min(Terrain3D.TerrainCameraState.MaxPitch, pitch));
            NotifyViewChanged();
            return true;
        }

        private void RootGrid_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
        {
            _pinchScaleAccumulator = 1.0;
        }

        /// <summary>PHONE-POI-PLAN Stage 4 - map-content tap dispatch. WinRT's own gesture
        /// recognizer already tells a genuine tap (small/no movement) apart from a pan/pinch
        /// (RootGrid's own ManipulationDelta handler above) - this event simply doesn't fire for
        /// a drag, so no extra "was this actually a tap" logic is needed here. Walks
        /// _tapTargets (built once in Initialize, sorted by descending TapPriority); the first
        /// target returning true from TryHandleTap wins and stops the walk - an untapped
        /// background gets no message yet (no module needs one), per IMapTapTarget's own doc
        /// comment.</summary>
        private void RootGrid_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (_surface != null) _surface.MarkActive();
            if (Layers.IsOpen) { Layers.Collapse(); return; }
            if (_tapTargets.Count == 0) return;
            if (IsOverlayTap(e.OriginalSource as DependencyObject)) return;   // a tap on chrome / a sheet must not also hit the POI under it

            Point pos = e.GetPosition(RootGrid);
            var context = new MapTapContext
            {
                ScreenX = pos.X * _displayScale,
                ScreenY = pos.Y * _displayScale,
                View = _transform.Current,
                SlopPixels = TapSlopPixels(),
            };

            foreach (var target in _tapTargets)
            {
                if (target.TryHandleTap(context)) return;
            }
        }

        private static readonly System.Collections.Generic.HashSet<string> OverlayNames = new System.Collections.Generic.HashSet<string>
        {
            "TopBar", "ZoomButtonsPanel", "Layers", "MenuOverlay", "DrawerPanel", "CardPanel", "NavRoot", "SheetRoot", "CardRoot",
        };

        /// <summary>True when the tapped element is inside the top bar, zoom buttons, layers control, menu or one of the bottom sheets (these are drawn over the map, and a
        /// Tapped event bubbles to RootGrid even when a button inside already handled it).</summary>
        private bool IsOverlayTap(DependencyObject source)
        {
            for (DependencyObject d = source; d != null && d != RootGrid; d = VisualTreeHelper.GetParent(d))
            {
                var fe = d as FrameworkElement;
                if (fe != null && !string.IsNullOrEmpty(fe.Name) && OverlayNames.Contains(fe.Name)) return true;
            }
            return false;
        }

        /// <summary>~9mm of touch slop in raw device pixels, per PHONE-APP-PLAN.md's own "Tap
        /// dispatch" section - computed from DisplayInformation.LogicalDpi (already in the same
        /// raw-pixel-per-inch terms _displayScale-corrected screen values use throughout this
        /// class), never hardcoded.</summary>
        private static double TapSlopPixels()
        {
            const double targetMm = 9.0;
            double dpi = DisplayInformation.GetForCurrentView().LogicalDpi;
            return targetMm / 25.4 * dpi;
        }

        private void RootGrid_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            if (HandleTilt(e)) return;

            // e.Position is the manipulation's pivot (gesture centroid for a two-finger
            // touch - the user's explicit choice, see PHONE-ROTATION-PLAN.md's Design
            // decisions), in the same DIP space e.Delta.Translation already uses -
            // _displayScale-corrected here too, matching every other screen-pixel value this
            // class hands to _transform.
            // A deliberate drag drops auto-centring; a deliberate two-finger twist drops
            // auto-rotate. Both are checked against a small threshold rather than != 0, because a
            // real touch always carries sub-pixel/sub-degree jitter and an exact-zero test would
            // disarm the follow the instant a finger rested on the screen.
            //
            // ZOOM deliberately does NOT disarm either one (the user's own call): pinching to see
            // more detail while navigating should keep the map locked to you.
            if (Math.Abs(e.Delta.Translation.X) > 0.5 || Math.Abs(e.Delta.Translation.Y) > 0.5)
                _followGps = false;
            if (Math.Abs(e.Delta.Rotation) > 0.5 && _rotationMode != RotationMode.Manual)
            {
                // Remember what to come back to - CycleRotationMode restores it on the next
                // compass tap.
                if (_rotationMode != RotationMode.Manual) _lastAutoRotationMode = _rotationMode;
                _rotationMode = RotationMode.Manual;
                UpdateNavigationPitch();
                // Abandon any slew in flight, or the map would keep turning under the user's
                // fingers for up to a second after they took over.
                _rotationSlewActive = false;
            }

            _transform.RotateAndPanBy(
                e.Position.X * _displayScale, e.Position.Y * _displayScale,
                e.Delta.Rotation,
                e.Delta.Translation.X * _displayScale, e.Delta.Translation.Y * _displayScale);

            // Discrete-step pinch-zoom - see _pinchScaleAccumulator's doc comment.
            // e.Delta.Scale is 1.0 (no-op) for a single-finger manipulation, so this is safe to
            // run unconditionally alongside the rotate/pan handling above rather than needing
            // its own touch-count branch.
            //
            // PHONE-HILLSHADE-PLAN.md Stage 0 - skip the accumulate/threshold check entirely on
            // a rotate-dominant frame (a two-finger rotate produces small-but-nonzero incidental
            // e.Delta.Scale jitter from natural finger drift, which used to compound across a
            // long rotate gesture until it crossed PinchZoomInThreshold/PinchZoomOutThreshold and
            // fired an ACCIDENTAL ZoomBy - that clears RendererModule._activeTiles wholesale via
            // OnViewChangedCore's z != _currentZoom branch, so the whole screen went blank and
            // re-rendered tile-by-tile mid-rotate). A frame is "rotate-dominant" when its
            // rotation delta is large relative to its scale delta - the exact ratio doesn't need
            // to be principled, just enough to separate "pure rotate with drift" from "real
            // pinch" (a deliberate pinch has |scale-1| an order of magnitude bigger than this).
            // Real two-finger pinch-zoom (large |e.Delta.Scale - 1|, small/zero rotation) is
            // unaffected - it never satisfies this condition.
            bool rotateDominant = Math.Abs(e.Delta.Rotation) > 2.0 &&
                Math.Abs(e.Delta.Rotation) > Math.Abs(e.Delta.Scale - 1.0) * 90.0;
            if (rotateDominant)
            {
                NotifyViewChanged();
                return;
            }

            _pinchScaleAccumulator *= e.Delta.Scale;
            if (_pinchScaleAccumulator >= PinchZoomInThreshold)
            {
                _transform.ZoomBy(1);
                _pinchScaleAccumulator = 1.0;
            }
            else if (_pinchScaleAccumulator <= PinchZoomOutThreshold)
            {
                _transform.ZoomBy(-1);
                _pinchScaleAccumulator = 1.0;
            }

            NotifyViewChanged();
        }

        /// <summary>A Button's Click does not stop its Tapped from bubbling to RootGrid_Tapped, so tapping + / - also hit the POI under the button (opened its page).</summary>
        private void ZoomButtonsPanel_Tapped(object sender, TappedRoutedEventArgs e) { e.Handled = true; }

        private void ZoomInButton_Click(object sender, RoutedEventArgs e)
        {
            _transform.ZoomBy(1);
            NotifyViewChanged();
        }

        private void ZoomOutButton_Click(object sender, RoutedEventArgs e)
        {
            _transform.ZoomBy(-1);
            NotifyViewChanged();
        }

        // Stage 2's debug rotation buttons (RotateLeft/RotateRight/ResetRotation) are gone -
        // the real two-finger gesture (Stage 5) is confirmed working on-device, and
        // CompassModule's own tap-to-reset (ResetRotationRequested) already covers the one of
        // the three worth keeping as a real feature.

        // PHONE-SEARCH-UI-PLAN.md - the Border's own Tapped just focuses the TextBox inside it
        // (tapping the icon or the padding, not the TextBox itself exactly, should still start
        // typing) - the real query handling lives in SearchBox_TextChanged/KeyDown below.
        private void SearchBar_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true; // don't let this bubble to RootGrid_Tapped (PHONE-POI-PLAN Stage 4's map-content tap dispatch)
            SearchBox.Focus(FocusState.Programmatic);
        }

        // Guards SearchBox.Text writes this file makes itself (SearchPanel's
        // QueryTextShouldChange, e.g. tapping a text-only suggestion) from re-entering
        // SearchBox_TextChanged and re-triggering a redundant suggest call for text that's
        // about to be replaced by a real search anyway.
        private bool _syncingSearchBoxFromPanel;

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            string text = SearchBox.Text;
            SearchHintText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
            SearchClearButton.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
            if (_syncingSearchBoxFromPanel) return;
            SearchPanel.OnQueryChanged(text);
        }

        private void SearchBox_GotFocus(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(SearchBox.Text)) SearchPanel.ShowHistory();
        }

        private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                SearchPanel.SubmitSearch(SearchBox.Text);
                e.Handled = true;

                // The on-screen keyboard stays up on Enter unless SearchBox actually loses
                // focus - submitting alone doesn't do that. The standard WP8.1/WinRT trick:
                // toggling IsEnabled forces an immediate, unconditional focus loss (works
                // regardless of what else on the page is even focusable), which is what
                // actually dismisses the SIP; re-enabling right after keeps the box tappable
                // again for a follow-up search. InputPane.TryHide() alone isn't enough here -
                // the SIP tends to reassert itself immediately while the TextBox that opened it
                // still holds focus.
                SearchBox.IsEnabled = false;
                SearchBox.IsEnabled = true;
            }
        }

        private void SearchClearButton_Click(object sender, RoutedEventArgs e)
        {
            ClearSearch();
        }

        /// <summary>PHONE-ROUTE-UI-PLAN.md - a route being adopted (MapPage.OnNavigatedTo, right
        /// alongside publishing RoutePlanAdopted) needs this too: real bug found on-device - a
        /// search result's card (SearchPanel's own bottom Border, opaque #EE background) was
        /// still showing UNDER the new route line/NavigationPanel after "Jet touto trasou", since
        /// nothing had ever told SearchPanel the search was done. Same cleanup
        /// SearchClearButton_Click already does, just reachable from outside this file too.</summary>
        public void ClearSearch()
        {
            _syncingSearchBoxFromPanel = true;
            try { SearchBox.Text = string.Empty; }
            finally { _syncingSearchBoxFromPanel = false; }
            SearchHintText.Visibility = Visibility.Visible;
            SearchClearButton.Visibility = Visibility.Collapsed;
            SearchPanel.Clear();
        }

        private void HamburgerButton_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
            MenuOverlay.Visibility = Visibility.Visible;
        }

        // Press feedback for the hamburger and the menu rows: a translucent white wash while a finger
        // is down (the elements are Grids with a Transparent background so their whole area is hit-testable).
        private static readonly Windows.UI.Xaml.Media.SolidColorBrush PressBrush =
            new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
        private static readonly Windows.UI.Xaml.Media.SolidColorBrush ClearBrush =
            new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.Transparent);

        private void Press_Pressed(object sender, PointerRoutedEventArgs e)
        {
            var g = sender as Grid;
            if (g != null) g.Background = PressBrush;
        }

        private void Press_Released(object sender, PointerRoutedEventArgs e)
        {
            var g = sender as Grid;
            if (g != null) g.Background = ClearBrush;
        }

        private void MenuScrim_Tapped(object sender, TappedRoutedEventArgs e)
        {
            MenuOverlay.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }

        private void MenuMyMaps_Tapped(object sender, TappedRoutedEventArgs e)
        {
            MenuOverlay.Visibility = Visibility.Collapsed;
            e.Handled = true;
            MyMapsPanel.Open();
        }

        private void MenuBackpack_Tapped(object sender, TappedRoutedEventArgs e)
        {
            MenuOverlay.Visibility = Visibility.Collapsed;
            e.Handled = true;
            TryNavigate(typeof(MapyCzWpClientRT.Pages.BackpackPage));
        }

        private void MenuSettings_Tapped(object sender, TappedRoutedEventArgs e)
        {
            MenuOverlay.Visibility = Visibility.Collapsed;
            e.Handled = true;
            TryNavigate(typeof(MapyCzWpClientRT.Pages.SettingsPage));
        }

        /// <summary>Opens another page. Posted to a fresh dispatcher turn - see <see cref="NavigateOnFreshDispatcherTurn"/>.</summary>
        private void TryNavigate(Type pageType, object parameter = null)
        {
            NavigateOnFreshDispatcherTurn(pageType, parameter);
        }

        private void ScenePanel_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_surface != null) _surface.OnPanelSizeChanged();
        }

        /// <summary>The user picked another map style: select it and restart the map streaming with it (the style files ship in the package).</summary>
        private void Layers_StyleSelected(MapStyleInfo style)
        {
            MapStyleSettings.SetCurrent(style);
            _surface.ReloadMap();
            Layers.Refresh();
            Layers.Collapse();
        }

        /// <summary>The ONLY place Frame.Navigate is actually called - always posted to a fresh
        /// dispatcher turn, never invoked synchronously on the current one.
        ///
        /// This is the fix for a native access violation (0xC0000005) opening SettingsPage/
        /// SpikePageRT from the hamburger menu. The tell was the timing, which is the exact
        /// OPPOSITE of what the in-flight guard above protects against: navigating while
        /// background work was running WORKED, and navigating once everything had settled (even
        /// 20s later) CRASHED. That inverts because the deferred path resolves from a bus handler
        /// inside an IDispatcher.RunOnUiThread callback - already a fresh dispatcher turn - while
        /// the immediate path ran Frame.Navigate synchronously inside MenuSettings_Tapped, i.e.
        /// while XAML was still dispatching that very tap AND still settling the layout pass the
        /// same handler had just triggered by collapsing MenuOverlay. Tearing the whole visual
        /// tree out from under both of those, in-stack, is what actually killed the process -
        /// not any background native work.
        ///
        /// Posting makes the immediate path structurally identical to the deferred one that was
        /// already empirically safe: the tap finishes dispatching, the menu's collapse lays out,
        /// the stack unwinds, and only then does the page swap. Cheap and uniform enough to
        /// route BOTH paths through it rather than leaving two different call shapes for the
        /// same operation.</summary>
        private void NavigateOnFreshDispatcherTurn(Type pageType, object parameter)
        {
            var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                (Window.Current.Content as Frame)?.Navigate(pageType, parameter);
            });
        }

        private void NotifyViewChanged()
        {
            _host?.NotifyViewChanged(_transform.Current);
            if (_surface != null) _surface.MarkActive();

            // Restart (not just start) the debounce on every change, so a continuous gesture
            // only ever writes once, after it settles - see SaveViewState's doc comment.
            _viewStateSaveTimer.Stop();
            _viewStateSaveTimer.Start();
        }
    }
}
