using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MapRender.Native;
using MapyCzWpClientRT.Platform;
using MapyCzWpClientRT.Terrain3D;

namespace MapyCzWpSilverlight
{
    /// <summary>Arguments of <see cref="MapyMapControl.MapTapped"/>: where the finger tapped (DIPs, relative to the control) and the targets the engine finds there
    /// (POIs, peaks, tappable markers), nearest first; empty when the tap hit nothing but the map.</summary>
    public sealed class MapTapEventArgs : EventArgs
    {
        /// <summary>Set by a handler to stop the control's own reaction to the tap (<see cref="MapyMapControl.OpenPoiInMapyCz"/>).</summary>
        public bool Handled { get; set; }
        public double X { get; internal set; }
        public double Y { get; internal set; }
        public IList<TerrainPickInfo> Picks { get; internal set; }
    }

    /// <summary>
    /// The map as a control other Silverlight 8.1 pages can embed: <c>&lt;map:MapyMapControl x:Name="Map" /&gt;</c>
    /// (br4-research/PHONE-SILVERLIGHT-PORT-PLAN.md). It owns one <see cref="DrawingSurface"/> whose content provider is native (<see cref="MapSurfaceHost"/>:
    /// D3D11 device + shared surface texture); once per frame the render thread calls back into <see cref="OnFrame"/>, which draws the shared 3D engine
    /// (<see cref="SurfaceRenderer"/>) on that device - the same engine, camera model and gestures as the WinRT app's map.
    ///
    /// Gestures: one finger pans, two fingers pinch (one zoom level per ~25 % change of the finger distance) and twist (rotation); in 3D, two fingers moving up
    /// or down together tilt the camera (decided once per gesture, from the first clear movement, like the WinRT map), a tap asks the engine what is under the finger
    /// (<see cref="MapTapped"/>). <see cref="Is3D"/> switches between the flat north-up-able view and the tilted perspective.
    ///
    /// The host app needs (README checklist in the plan): references to this library and to MapRender.Native, the SharpDX.WP8 registration in Package.appxmanifest
    /// with SharpDX.WP8.dll/.winmd as content, an ARM build, and the internet capability (elevation and map tiles come from mapy.cz unless cached).
    /// Threading: <see cref="OnFrame"/> and <see cref="OnDeviceLost"/> run on the surface's render thread, everything else on the UI thread.
    /// </summary>
    public class MapyMapControl : UserControl
    {
        private const double PinchZoomInThreshold = 1.25;
        private const double PinchZoomOutThreshold = 1.0 / PinchZoomInThreshold;
        private const double TiltStartDips = 14.0, TiltDegreesPerDip = 0.25, PinchStartDips = 16.0;
        private const double TapSlopDips = 34.0;                // ~9 mm

        private enum TwoFingerMode { Undecided, Tilt, PinchTwist }

        private readonly DrawingSurface _surface = new DrawingSurface();
        private MapSurfaceHost _host;
        private readonly SurfaceRenderer _renderer = new SurfaceRenderer();
        private double _scale = 1.0;

        // gesture state (UI thread)
        private double _lastPinchAngle = double.NaN;
        private double _pinchAccumulator = 1.0;
        private TwoFingerMode _twoFingerMode = TwoFingerMode.Undecided;
        // two-finger decision (tilt vs pinch/twist), from the fingers' contact points
        private bool _haveContacts;
        private double _lastCy, _lastDist;
        private double _sumDy, _sumDist, _sumArc;
        private string _gestureText = "-";

        public MapyMapControl()
        {
            Content = _surface;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            SizeChanged += (s, e) => UpdateViewport();
            ManipulationStarted += OnManipulationStarted;
            ManipulationDelta += OnManipulationDelta;
            ManipulationCompleted += (s, e) => ResetGesture();
            Tap += OnTap;
            _renderer.IntervalChanged = ms => { MapSurfaceHost host = _host; if (host != null) host.FrameIntervalMs = ms; };
            _renderer.FollowDisarmed = () =>
            {
                var handler = FollowChanged;
                if (handler != null) handler(this, EventArgs.Empty);
            };
        }

        // ---- public API ----

        /// <summary>The map's picture and the data the host draws on it; see <see cref="OverlayModel"/>. Survives the renderer being recreated.</summary>
        public OverlayModel Overlays { get { return _renderer.Overlays; } }

        /// <summary>One line about what the surface and the renderer did so far (native counters + fps); safe to read from the UI thread.</summary>
        public string Diagnostics
        {
            get
            {
                MapSurfaceHost host = _host;
                return (host != null ? host.Diagnostics() : "native: not loaded") + "\n" + _renderer.Status + "\ngesture: " + _gestureText;
            }
        }

        /// <summary>True once the first complete picture (terrain + map tiles) is on screen.</summary>
        public bool IsReady { get { return _renderer.IsReady; } }

        /// <summary>The picture is still filling in (tiles loading): a host can show a spinner.</summary>
        public bool IsBusy { get { return _renderer.IsBusy; } }

        /// <summary>Tilted 3D view instead of straight down.</summary>
        public bool Is3D
        {
            get { return _renderer.Is3D; }
            set { _renderer.Is3D = value; }
        }

        /// <summary>Angle below the horizon in 3D (90 = straight down); two fingers moving up/down change it.</summary>
        public double PitchDegrees
        {
            get { return _renderer.PitchDegrees; }
            set { _renderer.PitchDegrees = value; }
        }

        /// <summary>Show the vector map draped over the terrain. Off: the plain elevation colours.</summary>
        public bool DrapeMap
        {
            get { return _renderer.DrapeMap; }
            set { _renderer.DrapeMap = value; }
        }

        /// <summary>Street, place and peak names on the map.</summary>
        public bool PlaceNames
        {
            get { return _renderer.PlaceNames; }
            set { _renderer.PlaceNames = value; }
        }

        /// <summary>The POI icons.</summary>
        public bool Poi
        {
            get { return _renderer.Poi; }
            set { _renderer.Poi = value; }
        }

        /// <summary>Which POIs are drawn, by group: <c>Map.ShowPoiCategories(PoiCategory.Lifts | PoiCategory.Food)</c>. Everything else is hidden (icons and lift lines).
        /// The groups cover the server type ids seen so far (see <see cref="PoiCategories"/>); <see cref="ShowAllPoi"/> undoes it.</summary>
        public void ShowPoiCategories(PoiCategory categories)
        {
            _renderer.PoiTypeFilter = PoiCategories.Filter(categories);
        }

        /// <summary>No POI filter: every type is drawn.</summary>
        public void ShowAllPoi() { _renderer.PoiTypeFilter = null; }

        /// <summary>A custom POI filter on the server's type id (null = all). Runs on worker threads: keep it fast and free of side effects.</summary>
        public Func<long, bool> PoiTypeFilter
        {
            get { return _renderer.PoiTypeFilter; }
            set { _renderer.PoiTypeFilter = value; }
        }

        /// <summary>The POI types that arrived so far with counts and a sample title each, most frequent first - to find the type id of something that no
        /// <see cref="PoiCategory"/> covers.</summary>
        public IList<PoiTypeInfo> GetSeenPoiTypes() { return _renderer.PoiTypesSeen(); }

        /// <summary>The map style: "tourist" (default) or "winter" (ski runs and lifts emphasised). Switching restarts the map textures, labels and POI with the style's
        /// own tiles; both styles' files ship in the package and their caches are kept apart. The choice is stored in the app's settings (MapStyleSettings), so a style set before
        /// the first frame is the one that loads.</summary>
        public string MapStyle
        {
            get { return MapyCzWpClientRT.Core.MapStyleSettings.Current.Id; }
            set
            {
                MapyCzWpClientRT.Core.MapStyleInfo style = MapyCzWpClientRT.Core.MapStyleSettings.Get(value);
                if (style.Id == MapStyle) return;
                MapyCzWpClientRT.Core.MapStyleSettings.SetCurrent(style);
                _renderer.ReloadMap();
            }
        }

        /// <summary>The style ids <see cref="MapStyle"/> accepts.</summary>
        public static IList<string> AvailableMapStyles
        {
            get
            {
                var ids = new List<string>();
                foreach (MapyCzWpClientRT.Core.MapStyleInfo s in MapyCzWpClientRT.Core.MapStyleSettings.All) ids.Add(s.Id);
                return ids;
            }
        }

        /// <summary>Relief shading of the draped map.</summary>
        public bool Shading
        {
            get { return _renderer.Shading; }
            set { _renderer.Shading = value; }
        }

        /// <summary>Integer map zoom (1..20), the one the map tiles are drawn at.</summary>
        public int Zoom { get { return _renderer.Zoom; } }

        /// <summary>Degrees the map is turned clockwise (0 = north up).</summary>
        public double RotationDegrees
        {
            get { return _renderer.RotationDegrees; }
            set { _renderer.SetRotation(value); }
        }

        /// <summary>Centre of the view in degrees.</summary>
        public void GetCenter(out double latitude, out double longitude)
        {
            int zoom;
            double rotation;
            _renderer.GetView(out latitude, out longitude, out zoom, out rotation);
        }

        /// <summary>Moves to a position (the terrain around it is loaded) at a zoom level (default 14).</summary>
        public void CenterOn(double latitude, double longitude, int zoom = 14)
        {
            _renderer.CenterOn(latitude, longitude, zoom);
        }

        public void ZoomIn() { _renderer.ZoomBy(1); }
        public void ZoomOut() { _renderer.ZoomBy(-1); }

        /// <summary>North up again.</summary>
        public void ResetRotation() { _renderer.SetRotation(0); }

        /// <summary>The map style (MapStyleSettings) changed: restart map textures, labels and POIs with it.</summary>
        public void ReloadMap() { _renderer.ReloadMap(); }

        /// <summary>A tap: what is under the finger. Raised on the UI thread.</summary>
        public event EventHandler<MapTapEventArgs> MapTapped;

        // ---- hand-over to the Mapy.cz app ----

        /// <summary>Whether the host app writes itself into the shared app list (Documents\MapyCzCache\settings.ini) when the control loads, so other apps using the map can see it. Default true;
        /// set before the control is loaded.</summary>
        /// <summary>The name the host appears under in the shared app list; default the host's assembly name.</summary>
        public string AppName
        {
            get
            {
                if (_appName != null) return _appName;
                try { return Application.Current.GetType().Assembly.GetName().Name; } catch (Exception) { return null; }
            }
            set { _appName = value; }
        }
        private string _appName;

        public bool RegisterApp { get { return _registerApp; } set { _registerApp = value; } }
        private bool _registerApp = true;

        /// <summary>When true, tapping a POI icon opens that place in the Mapy.cz app (the <c>mapyczrt:place</c> link); without the app the system shows its own dialog.
        /// A handler of <see cref="MapTapped"/> can set <see cref="MapTapEventArgs.Handled"/> to keep a particular tap for itself. Default false.</summary>
        public bool OpenPoiInMapyCz { get; set; }

        /// <summary>
        /// Looks in the shared app list (<see cref="AppRegistry"/>, kept in Documents\MapyCzCache\settings.ini) for the Mapy.cz app. When it is there the control takes its package family
        /// name and switches <see cref="OpenPoiInMapyCz"/> on; returns whether it was found. The list says the app HAS run on this phone, not that it is still installed (see AppRegistry).
        /// Call it from the host after start-up, e.g. in the page's Loaded handler.
        /// </summary>
        public async System.Threading.Tasks.Task<bool> EnableMapyCzLinkIfInstalledAsync()
        {
            RegisteredApp app = await AppRegistry.FindHandlerAsync(MapyCzLink.Scheme);
            if (app == null) return false;
            MapyCzPackageFamilyName = app.Id;
            OpenPoiInMapyCz = true;
            return true;
        }

        /// <summary>The apps that have registered in the shared folder (Mapy.cz, hosts embedding this map), with version and last start.</summary>
        public static System.Threading.Tasks.Task<List<RegisteredApp>> GetRegisteredAppsAsync() { return AppRegistry.ReadAllAsync(); }

        /// <summary>Package family name of the Mapy.cz app (Package.Current.Id.FamilyName there). Optional: with it a missing app sends the user to exactly that app in the Store
        /// instead of the system's general "no app for this link" dialog (Windows Phone 8.1 cannot report beforehand whether a handler is installed).</summary>
        public string MapyCzPackageFamilyName { get; set; }

        /// <summary>Opens a tapped POI in the Mapy.cz app. False when the target has no place id (peaks and markers of the host) or the launch failed.</summary>
        public System.Threading.Tasks.Task<bool> OpenInMapyCzAsync(TerrainPickInfo pick)
        {
            if (pick == null || pick.PoiId == 0 || string.IsNullOrEmpty(pick.Source)) return System.Threading.Tasks.Task.FromResult(false);
            return MapyCzWpClientRT.Platform.MapyCzLink.LaunchAsync(
                MapyCzWpClientRT.Platform.MapyCzLink.BuildPlace(pick.PoiId, pick.Source, pick.Title, pick.Lat, pick.Lon), MapyCzPackageFamilyName);
        }

        // ---- the user's position (fed by the host) ----

        /// <summary>
        /// A GPS fix from the host (the control reads no sensors itself - a host that already has the GPS, like the ski tracker, just forwards every fix). Draws the
        /// location dot (smoothed between fixes), the accuracy ring and, once <see cref="UpdateHeading"/> was called, the heading arrow. Any thread.
        /// <paramref name="speedMps"/> and <paramref name="courseDegrees"/> (clockwise from north) are negative when the receiver gave none; <paramref name="timestamp"/> is when the
        /// receiver measured the fix (Geocoordinate.Timestamp), null = now. No fix for 10 s turns the dot grey.
        /// </summary>
        public void UpdatePosition(double latitude, double longitude, double accuracyMeters, double speedMps = -1, double courseDegrees = -1, DateTimeOffset? timestamp = null)
        {
            _renderer.UpdatePosition(latitude, longitude, accuracyMeters, speedMps, courseDegrees, timestamp);
        }

        /// <summary>The device's compass heading (degrees clockwise from north) and how far the magnetometer can be trusted (the arrow turns purple / red). Any thread.</summary>
        public void UpdateHeading(double degrees, MapyCzWpClientRT.Core.CompassQuality quality = MapyCzWpClientRT.Core.CompassQuality.Unknown)
        {
            _renderer.UpdateHeading(degrees, quality);
        }

        /// <summary>The position is unknown (location off): the dot and ring disappear.</summary>
        public void ClearPosition() { _renderer.ClearPosition(); }

        /// <summary>Glide the dot between fixes (default) or jump from fix to fix.</summary>
        public bool SmoothPosition
        {
            get { return _renderer.SmoothPosition; }
            set { _renderer.SmoothPosition = value; }
        }

        /// <summary>Keep the view on the position ("centre on me"). Setting true snaps to it at once; panning by hand switches it off (<see cref="FollowChanged"/>), zooming does not.</summary>
        public bool FollowPosition
        {
            get { return _renderer.FollowPosition; }
            set { _renderer.FollowPosition = value; }
        }

        /// <summary>While <see cref="FollowPosition"/>: turn the map so the direction of travel points up. Turning the map by hand switches it off.</summary>
        public bool FollowHeading
        {
            get { return _renderer.FollowHeading; }
            set { _renderer.FollowHeading = value; }
        }

        /// <summary>Where down the control the followed position sits, 0..1 (default 2/3, like the WinRT map, so more of the way ahead is visible).</summary>
        public double FollowAnchorFraction
        {
            get { return _renderer.FollowAnchorFraction; }
            set { _renderer.FollowAnchorFraction = value; }
        }

        /// <summary>A gesture switched <see cref="FollowPosition"/> (pan) or <see cref="FollowHeading"/> (twist) off: update the host's "centre on me" button. UI thread.</summary>
        public event EventHandler FollowChanged;

        /// <summary>Runs <paramref name="work"/> on the render thread before the next frame. The <see cref="Overlays"/> model is not thread-safe and the renderer reads it every
        /// frame: a host that changes it (markers, lines, models) must do so inside this call, not from its own thread.</summary>
        public void PostToRenderThread(Action work) { _renderer.Post(work); }

        // ---- lifecycle ----

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_host != null) return;
            _scale = 1.0;
            try { _scale = Application.Current.Host.Content.ScaleFactor / 100.0; } catch (Exception) { }
            _renderer.SetScale((float)_scale);
            UpdateViewport();
            if (RegisterApp) { var registered = AppRegistry.RegisterAsync(null, AppName); }       // this host appears in the shared app list (best effort, background)
            _host = new MapSurfaceHost();
            _host.Frame = OnFrame;
            _host.DeviceLost = OnDeviceLost;
            _surface.SetContentProvider(_host.CreateContentProvider());
            _renderer.MarkActive();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            // Silverlight disconnects the provider itself when the surface leaves the tree (DeviceLost fires on the render thread). The host object stays
            // referenced by the provider until then; Loaded creates a fresh one.
            _host = null;
        }

        private void UpdateViewport()
        {
            _renderer.SetViewport(ActualWidth * _scale, ActualHeight * _scale);
        }

        // ---- gestures (UI thread) ----

        private void ResetGesture()
        {
            _lastPinchAngle = double.NaN;
            _pinchAccumulator = 1.0;
            _twoFingerMode = TwoFingerMode.Undecided;
            _haveContacts = false;
            _sumDy = _sumDist = _sumArc = 0;
            _gestureText = "-";
        }

        private void OnManipulationStarted(object sender, ManipulationStartedEventArgs e)
        {
            ResetGesture();
            _renderer.MarkActive();
        }

        private void OnManipulationDelta(object sender, ManipulationDeltaEventArgs e)
        {
            double dx = e.DeltaManipulation.Translation.X, dy = e.DeltaManipulation.Translation.Y;
            double twist = 0, pinch = 1.0, pivotX = ActualWidth / 2.0, pivotY = ActualHeight / 2.0;
            bool two = e.PinchManipulation != null;

            if (two)
            {
                // The angle of the line through the two fingers; its change between events is the twist (clockwise positive, screen y points down).
                Point a = e.PinchManipulation.Current.PrimaryContact, b = e.PinchManipulation.Current.SecondaryContact;
                double angle = Math.Atan2(b.Y - a.Y, b.X - a.X) * 180.0 / Math.PI;
                if (!double.IsNaN(_lastPinchAngle))
                {
                    twist = angle - _lastPinchAngle;
                    if (twist > 180) twist -= 360;
                    if (twist < -180) twist += 360;
                }
                _lastPinchAngle = angle;
                pinch = e.PinchManipulation.DeltaScale > 0 ? e.PinchManipulation.DeltaScale : 1.0;
                pivotX = (a.X + b.X) / 2.0;
                pivotY = (a.Y + b.Y) / 2.0;
                double dist = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));

                if (!_haveContacts)
                {
                    // Second finger just arrived: a fresh two-finger gesture, decided from scratch.
                    _haveContacts = true;
                    _twoFingerMode = TwoFingerMode.Undecided;
                    _sumDy = _sumDist = _sumArc = 0;
                    _lastCy = pivotY;
                    _lastDist = dist;
                    twist = 0;
                }
                double cyDelta = pivotY - _lastCy, distDelta = dist - _lastDist;
                _lastCy = pivotY;
                _lastDist = dist;
                // Sideways motion of one finger relative to the other (how much a twist moves a fingertip), in DIPs.
                double arcDelta = twist * Math.PI / 180.0 * dist * 0.5;

                if (_renderer.Is3D && HandleTilt(cyDelta, distDelta, arcDelta)) { e.Handled = true; return; }
            }
            else
            {
                _lastPinchAngle = double.NaN;
                _haveContacts = false;
                _gestureText = "-";
            }

            _renderer.RotateAndPan(pivotX * _scale, pivotY * _scale, twist, dx * _scale, dy * _scale);

            // Discrete pinch zoom (one level per ~25 % change of the finger distance, accumulated against a baseline that is reset after every step). A frame
            // that is mostly rotation is skipped: natural finger drift during a twist would otherwise add up to an accidental zoom step.
            bool rotateDominant = Math.Abs(twist) > 2.0 && Math.Abs(twist) > Math.Abs(pinch - 1.0) * 90.0;
            if (two && !rotateDominant)
            {
                _pinchAccumulator *= pinch;
                if (_pinchAccumulator >= PinchZoomInThreshold) { _renderer.ZoomBy(1); _pinchAccumulator = 1.0; }
                else if (_pinchAccumulator <= PinchZoomOutThreshold) { _renderer.ZoomBy(-1); _pinchAccumulator = 1.0; }
            }
            e.Handled = true;
        }

        /// <summary>A two-finger frame in 3D: undecided or a tilt = consumed (nothing else may move the map this frame). Decided once, from the first clear movement, and kept
        /// until the fingers lift, so a sloppy pinch cannot tilt and a tilt cannot zoom. The decision compares how far the fingers' MIDPOINT moved vertically with how much they
        /// moved relative to each other (distance change + twist, both in DIPs): raw touch points always jitter a little, so a fixed small angle or scale threshold would call
        /// every two-finger drag a pinch before it had moved far enough to be a tilt.</summary>
        private bool HandleTilt(double cyDelta, double distDelta, double arcDelta)
        {
            if (_twoFingerMode == TwoFingerMode.Undecided)
            {
                _sumDy += cyDelta;
                _sumDist += distDelta;
                _sumArc += arcDelta;
                double together = Math.Abs(_sumDy);
                double apart = Math.Abs(_sumDist) + Math.Abs(_sumArc);
                if (together >= TiltStartDips && apart <= together * 0.6) _twoFingerMode = TwoFingerMode.Tilt;
                else if (apart >= PinchStartDips || (together >= TiltStartDips && apart > together * 0.6)) _twoFingerMode = TwoFingerMode.PinchTwist;
                _gestureText = _twoFingerMode + " (dy " + _sumDy.ToString("0") + ", apart " + apart.ToString("0") + ")";
                return _twoFingerMode != TwoFingerMode.PinchTwist;      // nothing moves until decided (a few frames); a tilt starts at once
            }
            _gestureText = _twoFingerMode.ToString();
            if (_twoFingerMode != TwoFingerMode.Tilt) return false;
            // Fingers up = tilt toward the horizon (lower pitch), like pushing the map away.
            _renderer.PitchDegrees = _renderer.PitchDegrees + cyDelta * TiltDegreesPerDip;
            return true;
        }

        private void OnTap(object sender, GestureEventArgs e)
        {
            Point p = e.GetPosition(this);
            _renderer.RequestTap(p.X * _scale, p.Y * _scale, TapSlopDips * _scale, picks =>
            {
                if (MapTapped == null && !OpenPoiInMapyCz) return;
                Dispatcher.BeginInvoke(() => OnMapTapped(p, picks));
            });
        }

        private void OnMapTapped(Point p, IList<TerrainPickInfo> picks)
        {
            var args = new MapTapEventArgs { X = p.X, Y = p.Y, Picks = picks };
            var handler = MapTapped;
            if (handler != null) handler(this, args);
            if (args.Handled || !OpenPoiInMapyCz) return;
            foreach (TerrainPickInfo pick in picks)          // nearest first
            {
                if (pick.PoiId == 0 || string.IsNullOrEmpty(pick.Source)) continue;
                var ignored = OpenInMapyCzAsync(pick);
                return;
            }
        }

        // ---- render thread ----

        private void OnFrame(long devicePtr, long contextPtr, long rtvPtr, int width, int height)
        {
            try
            {
                _renderer.Draw(new IntPtr(devicePtr), new IntPtr(contextPtr), new IntPtr(rtvPtr), width, height);
            }
            catch (Exception ex)
            {
                _renderer.Fail(ex);
            }
        }

        private void OnDeviceLost()
        {
            _renderer.ReleaseDeviceResources();
        }
    }
}
