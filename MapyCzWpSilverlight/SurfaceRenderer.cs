using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Map;
using MapyCzWpClientRT.Terrain3D;
using SharpDX;
using SharpDX.Direct3D11;

namespace MapyCzWpSilverlight
{
    /// <summary>
    /// What the map control draws into its surface: the shared 3D engine (<see cref="TerrainRenderer"/>) on the DrawingSurface's device, driven the same way the
    /// WinRT app drives it (MapSurface): the view is a <see cref="MapViewTransform"/> (centre, integer zoom, rotation) which every frame becomes the engine's
    /// orbit camera - straight down and orthographic in 2D, tilted perspective in 3D. Which map tile level is drawn, and the coarse-first / sharp-second
    /// loading of tiles, are the engine's own business (MapTextureManager) and follow from that camera.
    ///
    /// Threading: everything that touches the GPU runs on the render thread inside <see cref="Draw"/>; the UI thread (gestures, options) only leaves
    /// messages in fields guarded by <c>_lock</c>, which the next frame picks up.
    ///
    /// Lifetime: the device belongs to the surface, which hands the SAME device to every frame until it disconnects (suspend, lock, navigating away). The
    /// SharpDX wrappers are therefore created once and kept; every frame carries one extra COM reference per pointer, which is released again after the first.
    /// On disconnect <see cref="ReleaseDeviceResources"/> drops the renderer; the loaded terrain is CPU data and stays, the next connection uploads it again.
    /// </summary>
    internal sealed class SurfaceRenderer
    {
        private const double IdleSlowSeconds = 10, IdleSlowerSeconds = 20;
        private const float TiltedExaggeration = 1.5f;
        /// <summary>The renderer works in a flat local frame around the point the terrain was loaded at; past this distance from it the terrain is loaded again.</summary>
        private const double RecenterMeters = 120000;
        public const double DefaultPitchDegrees = 50.0;

        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly object _lock = new object();

        // ---- GPU objects (render thread only) ----
        private Device _device;
        private DeviceContext _context;
        private TerrainRenderer _terrain;
        private TerrainScene _scene;
        private TerrainScene _readyScene;           // loaded off-thread, uploaded by the next frame
        private bool _sceneUploaded;
        private bool _loadRunning, _recentering;
        private readonly TerrainCameraState _camera = new TerrainCameraState();
        private double _tileMetersZoom = -1, _tileMeters;
        private double _loadRetryAtMs;              // the first load failed (no network): try again no earlier than this
        private double _retryAtMs;                  // after a failed frame the renderer is rebuilt no earlier than this

        // ---- what the UI thread asks for (under _lock) ----
        private readonly MapViewTransform _transform = new MapViewTransform();
        private bool _is3D;
        private double _pitch = DefaultPitchDegrees;
        private bool _viewSet;
        private bool _loadRequested = true;
        private bool _reloadMap;
        private bool _optionsChanged = true;
        private bool _drape = true, _placeNames = true, _poi = true, _shading = true;
        private Func<long, bool> _poiFilter;                    // null = every POI type
        private volatile PoiTypeStats _poiStats;
        private float _scale = 1f;                          // physical pixels per DIP
        private double _lastActivityMs;
        private TapRequest _tap;

        private int _frames;
        private long _lastReportMs;
        private int _framesAtReport;
        private double _busyAtMs;
        private volatile string _status = "waiting for the first frame";
        private volatile string _loadStatus = "";
        private volatile bool _ready, _busy;
        private volatile int _frameIntervalMs;

        // ---- location (the host feeds fixes; see LocationLayer) ----
        private readonly LocationLayer _location = new LocationLayer();
        private bool _follow, _followHeading;
        private double _followAnchor = 2.0 / 3.0;           // where down the control the followed position sits (WinRT: two thirds of the visible map)
        private double _rotTarget, _lastSlewMs;
        private bool _slewActive;
        private readonly List<Action> _renderQueue = new List<Action>();

        /// <summary>Raised on the UI thread when a gesture switched following off (a pan) or the map was turned by hand (heading follow off).</summary>
        public Action FollowDisarmed;
        /// <summary>The idle throttle changed: the control hands the new interval to the native surface at once (a wake-up must not wait for the next frame).</summary>
        public Action<int> IntervalChanged;

        /// <summary>What the host app wants drawn on the map besides the map itself. Lives here, not in the renderer, so it survives the renderer being recreated.</summary>
        public OverlayModel Overlays { get; private set; }

        public SurfaceRenderer()
        {
            Overlays = new OverlayModel();
            _transform.CenterOnGps(50.0755, 14.4378, 14);       // Prague until the host says otherwise (the transform itself starts at the world's corner)
        }

        public string Status { get { return _status; } }

        /// <summary>True once the first complete picture (terrain + map tiles) has been drawn.</summary>
        public bool IsReady { get { return _ready; } }

        /// <summary>The picture is still filling in (tiles loading, uploads queued) - a host can show a spinner.</summary>
        public bool IsBusy { get { return _busy; } }

        /// <summary>How long the surface should wait before the next frame (0 = as fast as possible): the idle throttle, read by the control after every frame.</summary>
        public int FrameIntervalMs { get { return _frameIntervalMs; } }

        // ---- UI thread: view ----

        public void SetScale(float physicalPixelsPerDip)
        {
            lock (_lock) { _scale = physicalPixelsPerDip > 0 ? physicalPixelsPerDip : 1f; _transform.SetDisplayScale(_scale); }
        }

        /// <summary>The control's size in physical pixels (the viewport the gestures work in).</summary>
        public void SetViewport(double widthPx, double heightPx)
        {
            lock (_lock) { _transform.SetViewportSize(widthPx, heightPx); }
        }

        public void CenterOn(double lat, double lon, int zoom)
        {
            lock (_lock)
            {
                _transform.CenterOnGps(lat, lon, zoom);
                _viewSet = true;
                _loadRequested = true;
                Touch();
            }
        }

        public void GetView(out double lat, out double lon, out int zoom, out double rotation)
        {
            lock (_lock)
            {
                _transform.GetCenterLatLon(out lat, out lon);
                zoom = _transform.Current.Zoom;
                rotation = _transform.Current.RotationDegrees;
            }
        }

        public int Zoom { get { lock (_lock) return _transform.Current.Zoom; } }
        public double RotationDegrees { get { lock (_lock) return _transform.Current.RotationDegrees; } }

        public bool Is3D
        {
            get { lock (_lock) return _is3D; }
            set { lock (_lock) { _is3D = value; Touch(); } }
        }

        public double PitchDegrees
        {
            get { lock (_lock) return _pitch; }
            set { lock (_lock) { _pitch = Math.Max(TerrainCameraState.MinPitch, Math.Min(TerrainCameraState.MaxPitch, value)); Touch(); } }
        }

        public void ZoomBy(int delta)
        {
            lock (_lock) { _transform.ZoomBy(delta); Touch(); }
        }

        public void SetRotation(double degrees)
        {
            lock (_lock) { _transform.SetRotation(degrees); Touch(); }
        }

        /// <summary>Two-finger gesture frame in physical pixels: the pivot, the rotation (degrees, clockwise) and the translation, as one rigid transform of the map.</summary>
        public void RotateAndPan(double pivotXPx, double pivotYPx, double rotationDegrees, double dxPx, double dyPx)
        {
            bool disarmed = false;
            lock (_lock)
            {
                // A deliberate drag drops auto-centring, a deliberate twist drops auto-rotate; zoom drops neither (same as the WinRT map). Thresholds, not != 0:
                // a resting finger always carries sub-pixel jitter.
                if (_follow && (Math.Abs(dxPx) > 0.5 * _scale || Math.Abs(dyPx) > 0.5 * _scale)) { _follow = false; _followHeading = false; _slewActive = false; disarmed = true; }
                else if (_followHeading && Math.Abs(rotationDegrees) > 0.5) { _followHeading = false; _slewActive = false; disarmed = true; }
                _transform.RotateAndPanBy(pivotXPx, pivotYPx, rotationDegrees, dxPx, dyPx);
                Touch();
            }
            Action notify = FollowDisarmed;
            if (disarmed && notify != null) notify();
        }

        public void SetViewMode(bool drape, bool placeNames, bool poi, bool shading)
        {
            lock (_lock) { _drape = drape; _placeNames = placeNames; _poi = poi; _shading = shading; _optionsChanged = true; Touch(); }
        }

        public bool DrapeMap
        {
            get { lock (_lock) return _drape; }
            set { lock (_lock) { _drape = value; _optionsChanged = true; Touch(); } }
        }

        public bool PlaceNames
        {
            get { lock (_lock) return _placeNames; }
            set { lock (_lock) { _placeNames = value; _optionsChanged = true; Touch(); } }
        }

        public bool Poi
        {
            get { lock (_lock) return _poi; }
            set { lock (_lock) { _poi = value; _optionsChanged = true; Touch(); } }
        }

        /// <summary>Only POIs whose server type id passes are drawn (null = all). Changing it restarts the POI blocks; they come back from the disk cache.</summary>
        public Func<long, bool> PoiTypeFilter
        {
            get { lock (_lock) return _poiFilter; }
            set { lock (_lock) { _poiFilter = value; _optionsChanged = true; Touch(); } }
        }

        /// <summary>POI types seen so far (empty until the first POI block arrived).</summary>
        public List<PoiTypeInfo> PoiTypesSeen()
        {
            PoiTypeStats stats = _poiStats;
            return stats != null ? stats.Snapshot() : new List<PoiTypeInfo>();
        }

        public bool Shading
        {
            get { lock (_lock) return _shading; }
            set { lock (_lock) { _shading = value; _optionsChanged = true; Touch(); } }
        }

        /// <summary>The map style changed: textures, labels and POIs are restarted with the selected style.</summary>
        public void ReloadMap()
        {
            lock (_lock) { _reloadMap = true; Touch(); }
        }

        /// <summary>Full frame rate again (the idle throttle waits for this to be quiet).</summary>
        public void MarkActive()
        {
            lock (_lock) Touch();
        }

        private void Touch()
        {
            _lastActivityMs = _clock.ElapsedMilliseconds;
            SetInterval(0);
        }

        private void SetInterval(int ms)
        {
            if (_frameIntervalMs == ms) return;
            _frameIntervalMs = ms;
            Action<int> changed = IntervalChanged;
            if (changed != null) changed(ms);
        }

        /// <summary>Runs the work on the render thread before the next frame (the OverlayModel is only touched there).</summary>
        public void Post(Action work)
        {
            lock (_lock) { _renderQueue.Add(work); Touch(); }
        }

        // ---- UI thread: location ----

        public void UpdatePosition(double lat, double lon, double accuracyMeters, double speedMps, double courseDegrees, DateTimeOffset? timestamp)
        {
            _location.Update(lat, lon, accuracyMeters, speedMps, courseDegrees, timestamp);
            SetInterval(0);             // a fix wakes the throttled surface; the next frame decides again (the dot keeps it lively while it glides)
        }

        public void UpdateHeading(double degrees, CompassQuality quality)
        {
            _location.SetHeading(degrees, quality);
            SetInterval(0);
        }

        public void ClearPosition() { _location.Clear(); SetInterval(0); }

        public bool SmoothPosition { get { return _location.Smoothing; } set { _location.Smoothing = value; } }

        /// <summary>Keep the view centred on the position (re-arming snaps to it at once).</summary>
        public bool FollowPosition
        {
            get { lock (_lock) return _follow; }
            set { lock (_lock) { _follow = value; if (!value) { _followHeading = false; _slewActive = false; } Touch(); } }
        }

        /// <summary>While following: turn the map so the direction of travel points up (needs course or movement; slews at 90 degrees/s, ignores changes under 5 degrees).</summary>
        public bool FollowHeading
        {
            get { lock (_lock) return _followHeading; }
            set { lock (_lock) { _followHeading = value; if (!value) _slewActive = false; Touch(); } }
        }

        public double FollowAnchorFraction
        {
            get { lock (_lock) return _followAnchor; }
            set { lock (_lock) { _followAnchor = Math.Max(0.1, Math.Min(0.9, value)); Touch(); } }
        }

        /// <summary>A tap in physical pixels: the next frame asks the engine what is there and <paramref name="done"/> is called on the render thread.</summary>
        public void RequestTap(double xPx, double yPx, double radiusPx, Action<List<TerrainPickInfo>> done)
        {
            lock (_lock) { _tap = new TapRequest { X = xPx, Y = yPx, Radius = radiusPx, Done = done }; Touch(); }
        }

        private sealed class TapRequest
        {
            public double X, Y, Radius;
            public Action<List<TerrainPickInfo>> Done;
        }

        // ---- render thread ----

        public void Draw(IntPtr devicePtr, IntPtr contextPtr, IntPtr rtvPtr, int width, int height)
        {
            if (_device == null)
            {
                _device = new Device(devicePtr);            // takes over the extra reference the native side added
                _context = new DeviceContext(contextPtr);
            }
            else
            {
                Marshal.Release(devicePtr);
                Marshal.Release(contextPtr);
            }

            RunQueued();
            _location.EnsureSprites(Overlays, Post);

            using (var rtv = new RenderTargetView(rtvPtr))
            {
                _context.ClearRenderTargetView(rtv, TerrainRenderer.SkyColor);
                if (_terrain == null && _clock.ElapsedMilliseconds >= _retryAtMs) CreateRenderer();
                if (_terrain != null) DrawScene(rtv, width, height);
            }
            UpdateIdle();
            Report(width, height);
        }

        private void RunQueued()
        {
            List<Action> work = null;
            lock (_lock)
            {
                if (_renderQueue.Count > 0) { work = new List<Action>(_renderQueue); _renderQueue.Clear(); }
            }
            if (work == null) return;
            foreach (Action a in work)
            {
                try { a(); }
                catch (Exception ex) { Terrain3DLog.Write("SL map: posted work EXCEPTION " + ex.Message); }
            }
        }

        private void CreateRenderer()
        {
            var sw = Stopwatch.StartNew();
            _terrain = new TerrainRenderer(_device, _context);      // compiles every layer's shaders through the native D3DCompile
            _poiStats = _terrain.PoiTypes;
            _sceneUploaded = false;
            lock (_lock) { _optionsChanged = true; }
            Terrain3DLog.Write("SL map: TerrainRenderer created in " + sw.ElapsedMilliseconds + " ms, feature level " + _device.FeatureLevel);
        }

        private void DrawScene(RenderTargetView rtv, int width, int height)
        {
            MapViewState view;
            bool is3D, load, options, reload, drape, names, poi, shading;
            Func<long, bool> poiFilter;
            double pitch;
            float scale;
            TapRequest tap;
            double plat, plon, pbearing;
            bool phasBearing;
            bool located = _location.Advance(out plat, out plon, out pbearing, out phasBearing);
            lock (_lock)
            {
                if (width > 0 && _transform.Current.ViewportWidth < 1) _transform.SetViewportSize(width, height);
                if (_follow && located) FollowStep(plat, plon, pbearing, phasBearing);
                view = _transform.Current;
                is3D = _is3D; pitch = _pitch; scale = _scale;
                load = _loadRequested; _loadRequested = false;
                options = _optionsChanged; _optionsChanged = false;
                reload = _reloadMap; _reloadMap = false;
                drape = _drape; names = _placeNames; poi = _poi; shading = _shading; poiFilter = _poiFilter;
                tap = _tap; _tap = null;
            }

            _location.Draw(Overlays, view);
            if (load || (_scene == null && !_loadRunning && _readyScene == null && _clock.ElapsedMilliseconds >= _loadRetryAtMs))
            {
                double lat, lon;
                lock (_lock) { _transform.GetCenterLatLon(out lat, out lon); }
                StartLoad(lat, lon);
            }

            TerrainScene ready = _readyScene;
            if (ready != null)
            {
                _readyScene = null;
                _scene = ready;
                _tileMetersZoom = -1;
                _sceneUploaded = false;
            }
            if (_scene != null && !_sceneUploaded)
            {
                _terrain.SetScene(_scene);
                _sceneUploaded = true;
                options = true;
            }

            if (options)
            {
                _terrain.DrapeEnabled = drape;
                _terrain.PlaceNamesEnabled = names;
                _terrain.PoiEnabled = poi;
                _terrain.PoiTypeFilter = poiFilter;
                _terrain.ShadingEnabled = shading;
                _terrain.UiScale = scale;
                _terrain.Overlays = Overlays;
            }
            if (reload) _terrain.ReloadMap();

            if (_scene == null) return;             // nothing to draw until the terrain around the centre is loaded
            ApplyView(view, is3D, pitch);
            _terrain.Render(rtv, width, height, _camera, is3D ? TiltedExaggeration : 1f);

            if (tap != null)
            {
                List<TerrainPickInfo> picks = null;
                try { picks = _terrain.PickAll((float)tap.X, (float)tap.Y, (float)tap.Radius); }
                catch (Exception ex) { Terrain3DLog.Write("SL map: pick EXCEPTION " + ex.Message); }
                try { tap.Done(picks ?? new List<TerrainPickInfo>()); } catch (Exception) { }
            }

            _ready = _terrain.FirstLoadDone;
            _busy = _terrain.Busy || !_ready;
            if (_busy) _busyAtMs = _clock.ElapsedMilliseconds;
            if (Overlays.AnimationActive) { lock (_lock) Touch(); }
        }

        private const double RotationFollowThresholdDegrees = 5.0, RotationSlewDegreesPerSecond = 90.0;

        private static double NormalizeDegrees(double d) { d %= 360.0; return d < 0 ? d + 360.0 : d; }
        private static double NormalizeSigned(double d) { d = NormalizeDegrees(d); return d > 180.0 ? d - 360.0 : d; }

        /// <summary>Under _lock, render thread: keeps the view on the (smoothed) position, and turns the map to the direction of travel when asked. The anchor is not the
        /// rotation pivot (that is the viewport centre), so the centre is re-anchored after every turn.</summary>
        private void FollowStep(double lat, double lon, double bearing, bool hasBearing)
        {
            MapViewState v = _transform.Current;
            if (v.ViewportWidth < 1) return;
            double nowMs = _clock.ElapsedMilliseconds;
            if (_followHeading && hasBearing)
            {
                double desired = NormalizeDegrees(-bearing);
                double reference = _slewActive ? _rotTarget : v.RotationDegrees;
                if (Math.Abs(NormalizeSigned(desired - reference)) >= RotationFollowThresholdDegrees)
                {
                    _rotTarget = desired;
                    _slewActive = true;
                    _lastSlewMs = nowMs;
                }
            }
            if (_slewActive)
            {
                double dt = (nowMs - _lastSlewMs) / 1000.0;
                _lastSlewMs = nowMs;
                double remaining = NormalizeSigned(_rotTarget - v.RotationDegrees);
                double maxStep = RotationSlewDegreesPerSecond * Math.Max(0.0, dt);
                if (Math.Abs(remaining) <= maxStep) { _transform.SetRotation(_rotTarget); _slewActive = false; }
                else _transform.SetRotation(NormalizeDegrees(v.RotationDegrees + (remaining > 0 ? maxStep : -maxStep)));
            }
            _transform.CenterOnGpsAtScreenPoint(lat, lon, v.Zoom, v.ViewportWidth / 2.0, v.ViewportHeight * _followAnchor);
        }

        /// <summary>Ground metres of one map tile at an integer zoom, in the renderer's local frame (the same at every position).</summary>
        private double TileMeters(int zoom)
        {
            if (_tileMetersZoom == zoom) return _tileMeters;
            double ax, az, bx, bz;
            _scene.Field.TileToLocal(zoom, 0, 0, out ax, out az);
            _scene.Field.TileToLocal(zoom, 1, 0, out bx, out bz);
            _tileMeters = Math.Sqrt((bx - ax) * (bx - ax) + (bz - az) * (bz - az));
            _tileMetersZoom = zoom;
            return _tileMeters;
        }

        /// <summary>The map's centre/zoom/rotation as the engine's camera. Zoom is the old 2D map's: one map tile pixel is one screen pixel (times the tile render
        /// scale), so text and lines have the size the style gives them. A positive rotation turns the map clockwise, i.e. the compass bearing at the top of the
        /// screen is its negative.</summary>
        private void ApplyView(MapViewState v, bool is3D, double pitch)
        {
            double lon = v.CenterX * 360.0 - 180.0;
            double lat = Math.Atan(Math.Sinh(Math.PI * (1.0 - 2.0 * v.CenterY))) * 180.0 / Math.PI;
            double x, z;
            _scene.Field.LatLonToLocal(lat, lon, out x, out z);
            if (!_recentering && !_loadRunning && (Math.Abs(x) > RecenterMeters || Math.Abs(z) > RecenterMeters))
            {
                _recentering = true;
                Terrain3DLog.Write("SL map: " + (int)(Math.Max(Math.Abs(x), Math.Abs(z)) / 1000) + " km from the loaded area - loading the terrain around the centre");
                StartLoad(lat, lon);
            }
            double tilePx = Math.Round(MapRender.Render.TileRenderer.OutputSize * v.TileRenderScale);
            double mpp = TileMeters(v.Zoom) / tilePx;                       // ground metres per screen pixel

            _camera.TargetX = x;
            _camera.TargetZ = z;
            _camera.YawDegrees = -v.RotationDegrees;
            _camera.Distance = mpp * Math.Max(1.0, v.ViewportHeight) / (2.0 * Math.Tan(TerrainCameraState.FovDegrees * Math.PI / 360.0));
            _camera.Orthographic = !is3D;
            _camera.PitchDegrees = pitch;
            _camera.Clamp();
        }

        private void StartLoad(double lat, double lon)
        {
            if (_loadRunning) { lock (_lock) { _loadRequested = true; } return; }   // one load at a time; asked again after it
            _loadRunning = true;
            _loadStatus = "loading elevation at " + lat.ToString("0.0000") + ", " + lon.ToString("0.0000") + " ...";
            var ignored = LoadAsync(lat, lon);
        }

        private async Task LoadAsync(double lat, double lon)
        {
            try
            {
                TerrainScene scene = await TerrainSceneLoader.LoadAsync(lat, lon, s => _loadStatus = s);
                if (scene == null) { _loadStatus = "no elevation data could be loaded (network?)"; _loadRetryAtMs = _clock.ElapsedMilliseconds + 10000; }
                else { _readyScene = scene; _loadStatus = ""; }
            }
            catch (Exception ex)
            {
                _loadStatus = "ERROR loading the scene: " + ex.GetType().Name + ": " + ex.Message;
                _loadRetryAtMs = _clock.ElapsedMilliseconds + 10000;
                Terrain3DLog.Write("SL map: scene load EXCEPTION " + ex);
            }
            finally { _loadRunning = false; _recentering = false; }
        }

        /// <summary>Idle throttle (same as the WinRT map): nothing moving for 10 s -> 5 fps, 20 s and settled -> 2 fps. A load in progress keeps 5 fps. While the dot glides
        /// between fixes or the map turns to the heading, an idle map still runs at 20 fps. The new interval goes to the native surface at once.</summary>
        private void UpdateIdle()
        {
            double now = _clock.ElapsedMilliseconds, last;
            lock (_lock) last = _lastActivityMs;
            double idle = (now - last) / 1000.0;
            int interval;
            if (idle < IdleSlowSeconds || (!_ready && idle < 60.0)) interval = 0;
            else
            {
                bool loading = (now - _busyAtMs) < 2000.0;
                interval = (idle >= IdleSlowerSeconds && !loading) ? 500 : 200;
            }
            if (interval > 50 && (_location.Animating || _slewActive)) interval = 50;
            SetInterval(interval);
        }

        private void Report(int width, int height)
        {
            _frames++;
            long now = _clock.ElapsedMilliseconds;
            if (_frames == 1 || now - _lastReportMs >= 1000)
            {
                double fps = _lastReportMs == 0 ? 0 : (_frames - _framesAtReport) * 1000.0 / (now - _lastReportMs);
                string tree = _terrain != null ? _terrain.TreeStats + "  " + _terrain.TriangleCount + " tris, " + _terrain.BillboardCount + " POI" : "no renderer";
                _status = "frame " + _frames + ", " + width + "x" + height + ", " + fps.ToString("0.0") + " fps, FL " + _device.FeatureLevel +
                          (_frameIntervalMs > 0 ? ", idle " + _frameIntervalMs + " ms" : "") + (_loadStatus.Length > 0 ? "\n" + _loadStatus : "") + "\n" + tree;
                _lastReportMs = now;
                _framesAtReport = _frames;
            }
        }

        public void Fail(Exception ex)
        {
            _status = "ERROR " + ex.GetType().Name + ": " + ex.Message;
            Terrain3DLog.Write("SL map: frame EXCEPTION " + ex);
            // A failing frame would repeat sixty times a second: drop the renderer and try again in a few seconds (the scene stays).
            try { if (_terrain != null) _terrain.Dispose(); } catch (Exception) { }
            _terrain = null;
            _sceneUploaded = false;
            _retryAtMs = _clock.ElapsedMilliseconds + 3000;
        }

        /// <summary>The surface let go of its device (suspend, lock, navigated away): drop everything that lives on it. The next connection starts again from the
        /// loaded terrain (CPU data).</summary>
        public void ReleaseDeviceResources()
        {
            try { if (_terrain != null) _terrain.Dispose(); } catch (Exception) { }
            _terrain = null;
            _sceneUploaded = false;
            if (_context != null) { try { _context.Dispose(); } catch (Exception) { } _context = null; }
            if (_device != null) { try { _device.Dispose(); } catch (Exception) { } _device = null; }
            lock (_lock) { _optionsChanged = true; }
            _status = "device released (surface disconnected) after " + _frames + " frames";
        }
    }
}
