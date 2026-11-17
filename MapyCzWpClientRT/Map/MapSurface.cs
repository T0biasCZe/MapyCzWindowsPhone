using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Windows.Graphics.Display;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Terrain3D;

namespace MapyCzWpClientRT.Map
{
    /// <summary>
    /// The map's picture: owns the SwapChainPanel's renderer (the modular 3D renderer in Terrain3D/), loads the terrain around
    /// the map's centre, runs the render loop and turns the map's camera model (<see cref="MapViewTransform"/>: centre, zoom,
    /// rotation) into the renderer's camera every frame - straight down like the old 2D map, or tilted in 3D mode.
    ///
    /// THREADING: every D3D call - device creation, upload, drawing, disposal - happens on the UI thread; background work is
    /// CPU and network only. SharpDX is reached only through <see cref="Terrain3DLauncher"/> (the host travels as object), so a
    /// SharpDX load failure becomes a logged message instead of a process-killing JIT-time exception.
    ///
    /// Idle throttle: nothing moving and nothing loading -> the per-vsync loop stops and the picture is redrawn from a slow
    /// timer (5 fps after 10 s, 2 fps after 20 s) to save battery and heat. Input, or the renderer reporting new data,
    /// returns to full rate.
    /// </summary>
    internal sealed class MapSurface : IMapScene
    {
        private const double IdleSlowSeconds = 10, IdleSlowerSeconds = 20;
        private const float TiltedExaggeration = 1.5f;

        /// <summary>The renderer works in a flat local frame around the point the terrain was loaded at, bounded so float32 positions stay accurate. Past this
        /// distance from that point the terrain is loaded again around the current centre.</summary>
        private const double RecenterMeters = 120000;
        public const double DefaultPitchDegrees = 50.0;

        private readonly SwapChainPanel _panel;
        private readonly MapViewTransform _transform;
        private readonly CoreDispatcher _dispatcher;
        private readonly IModuleBus _bus;
        private readonly TerrainCameraState _camera = new TerrainCameraState();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        /// <summary>What the host app wants drawn on the map besides the map itself (GPS marker, pins, routes, tracks). Lives here, not in the
        /// renderer, so it survives the renderer being recreated.</summary>
        public OverlayModel Overlays { get; } = new OverlayModel();

        IList<TerrainPickInfo> IMapScene.PickAll(double screenXPx, double screenYPx, double radiusPx) { return PickAll(screenXPx, screenYPx, radiusPx); }

        private object _host;
        private TerrainScene _scene;
        private bool _sceneLoadStarted, _renderHooked, _paused = true, _destroyed, _recentering;
        private bool _firstLoadDone, _loadingPublished;
        private double _lastActivity, _lastBusy;
        private DispatcherTimer _idleTimer;
        private bool _idleMode;
        private double _tileMetersZoom = -1, _tileMeters;

        /// <summary>Tilted 3D view instead of straight down.</summary>
        public bool Is3D { get; set; }

        /// <summary>Angle below the horizon in 3D mode (90 = straight down); the tilt gesture changes it.</summary>
        public double PitchDegrees { get; set; } = DefaultPitchDegrees;

        /// <summary>True once the first complete picture (terrain + map tiles) is on screen.</summary>
        public bool IsReady { get { return _firstLoadDone; } }

        public MapSurface(SwapChainPanel panel, MapViewTransform transform, CoreDispatcher dispatcher, IModuleBus bus)
        {
            _panel = panel;
            _transform = transform;
            _dispatcher = dispatcher;
            _bus = bus;
        }

        // ---- lifecycle ----

        /// <summary>The map control is in the visual tree: (re)start drawing.</summary>
        public void Resume()
        {
            _paused = false;
            if (_host == null) TryCreateHost();
            MarkActive();
        }

        /// <summary>The map control left the visual tree (another page is showing): stop drawing and give the GPU memory back. The loaded terrain
        /// stays (it is CPU data); the renderer is rebuilt from it by <see cref="Resume"/>.</summary>
        public void Pause()
        {
            _paused = true;
            DestroyHost();
            _destroyed = false;
        }

        /// <summary>The panel's size changed (rotation, first layout): the swap chain is recreated at the new size.</summary>
        public void OnPanelSizeChanged()
        {
            if (_paused) return;
            if (_host == null) { TryCreateHost(); return; }
            if (_panel.ActualWidth < 2 || _panel.ActualHeight < 2) return;

            // Same device and renderer, new buffer size: nothing that is loaded is lost (a keyboard or a rotation must not restart the map).
            double scale = Math.Max(1.0, DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel);
            try
            {
                Terrain3DLauncher.Resize(_host, (int)Math.Round(_panel.ActualWidth * scale), (int)Math.Round(_panel.ActualHeight * scale),
                                         (float)_panel.CompositionScaleX, (float)_panel.CompositionScaleY);
                MarkActive();
            }
            catch (Exception ex)
            {
                Terrain3DLog.Write("MapSurface: resize failed, recreating the renderer: " + ex.GetType().Name + ": " + ex.Message);
                TryCreateHost();
            }
        }

        private void HookRendering()
        {
            if (_renderHooked) return;
            CompositionTarget.Rendering += OnRendering;
            _renderHooked = true;
        }

        private void UnhookRendering()
        {
            if (!_renderHooked) return;
            CompositionTarget.Rendering -= OnRendering;
            _renderHooked = false;
        }

        private void TryCreateHost()
        {
            if (_panel.ActualWidth < 2 || _panel.ActualHeight < 2) return;
            DestroyHost();
            _destroyed = false;

            double scale = Math.Max(1.0, DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel);
            int pw = (int)Math.Round(_panel.ActualWidth * scale);
            int ph = (int)Math.Round(_panel.ActualHeight * scale);
            Terrain3DLog.Write("MapSurface: creating the renderer " + pw + "x" + ph + " px, scale " + scale);
            try
            {
                _host = Terrain3DLauncher.TryCreate(_panel, pw, ph, Terrain3DLog.Write);
                Terrain3DLauncher.SetUiScale(_host, (float)scale);
                Terrain3DLauncher.SetDrawOptions(_host, true, true, 1f, HillshadeSettings.Load());
                Terrain3DLauncher.SetOverlays(_host, Overlays);
                if (_scene != null) UploadScene();
                else StartSceneLoad();
                HookRendering();
            }
            catch (Exception ex)
            {
                Terrain3DLog.Write("MapSurface: renderer init EXCEPTION " + ex);
                _host = null;
            }
        }

        private void DestroyHost()
        {
            if (_idleTimer != null) _idleTimer.Stop();
            _idleMode = false;
            UnhookRendering();
            if (_host != null)
            {
                try { Terrain3DLauncher.Dispose(_host); } catch { }
                _host = null;
            }
            _firstLoadDone = false;
            _destroyed = true;
        }

        // ---- scene ----

        private void StartSceneLoad()
        {
            if (_sceneLoadStarted) return;
            _sceneLoadStarted = true;
            double lat, lon;
            _transform.GetCenterLatLon(out lat, out lon);
            var ignored = LoadSceneAsync(lat, lon);
        }

        private async Task LoadSceneAsync(double lat, double lon)
        {
            try
            {
                TerrainScene scene = await TerrainSceneLoader.LoadAsync(lat, lon, _ => { });
                if (scene == null)
                {
                    Terrain3DLog.Write("MapSurface: no elevation data could be loaded");
                    _sceneLoadStarted = false;
                    return;
                }
                _scene = scene;
                _tileMetersZoom = -1;
                if (_host != null) UploadScene();
            }
            catch (Exception ex)
            {
                Terrain3DLog.Write("MapSurface: scene load EXCEPTION " + ex);
                _sceneLoadStarted = false;
            }
            finally { _recentering = false; }
        }

        private void UploadScene()
        {
            try { Terrain3DLauncher.SetScene(_host, _scene); }
            catch (Exception ex) { Terrain3DLog.Write("MapSurface: scene upload EXCEPTION " + ex); }
        }

        /// <summary>The map style changed: restart map textures, labels and POIs with the selected style.</summary>
        public void ReloadMap()
        {
            if (_host == null) return;
            try { Terrain3DLauncher.ReloadMap(_host); }
            catch (Exception ex) { Terrain3DLog.Write("MapSurface: reload EXCEPTION " + ex); }
            MarkActive();
        }

        // ---- picking (physical pixels) ----

        public TerrainPickInfo Pick(double xPx, double yPx, double radiusPx)
        {
            if (_host == null) return null;
            try { return Terrain3DLauncher.Pick(_host, (float)xPx, (float)yPx, (float)radiusPx); }
            catch (Exception ex) { Terrain3DLog.Write("MapSurface: pick EXCEPTION " + ex); return null; }
        }

        public List<TerrainPickInfo> PickAll(double xPx, double yPx, double radiusPx)
        {
            if (_host == null) return new List<TerrainPickInfo>();
            try { return Terrain3DLauncher.PickAll(_host, (float)xPx, (float)yPx, (float)radiusPx); }
            catch (Exception ex) { Terrain3DLog.Write("MapSurface: pick EXCEPTION " + ex); return new List<TerrainPickInfo>(); }
        }

        // ---- camera ----

        /// <summary>Called when the user moves the map or presses something: full frame rate again.</summary>
        public void MarkActive()
        {
            _lastActivity = _clock.Elapsed.TotalSeconds;
            if (_idleMode) ExitIdle();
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

        /// <summary>The map's centre/zoom/rotation as the renderer's camera. Zoom is the old 2D map's: one map tile pixel is
        /// one screen pixel, so text and lines have the size the style gives them. A positive rotation turns the map
        /// clockwise, i.e. the compass bearing at the top of the screen is its negative.</summary>
        private void ApplyView()
        {
            MapViewState v = _transform.Current;
            double lon = v.CenterX * 360.0 - 180.0;
            double lat = Math.Atan(Math.Sinh(Math.PI * (1.0 - 2.0 * v.CenterY))) * 180.0 / Math.PI;
            double x, z;
            _scene.Field.LatLonToLocal(lat, lon, out x, out z);
            if (!_recentering && (Math.Abs(x) > RecenterMeters || Math.Abs(z) > RecenterMeters))
            {
                _recentering = true;
                Terrain3DLog.Write("MapSurface: " + (int)(Math.Max(Math.Abs(x), Math.Abs(z)) / 1000) + " km from the loaded area - loading the terrain around the centre");
                var ignored = LoadSceneAsync(lat, lon);
            }
            double tilePx = Math.Round(MapRender.Render.TileRenderer.OutputSize * v.TileRenderScale);
            double mpp = TileMeters(v.Zoom) / tilePx;                       // ground metres per screen pixel

            _camera.TargetX = x;
            _camera.TargetZ = z;
            _camera.YawDegrees = -v.RotationDegrees;
            _camera.Distance = mpp * Math.Max(1.0, v.ViewportHeight) / (2.0 * Math.Tan(TerrainCameraState.FovDegrees * Math.PI / 360.0));
            _camera.Orthographic = !Is3D;
            _camera.PitchDegrees = PitchDegrees;
            _camera.Clamp();
        }

        // ---- per frame ----

        private void OnRendering(object sender, object e)
        {
            RenderOnce();
            if (_idleMode || _destroyed || _host == null) return;
            // Never throttle during the first load (the scene is still filling in); a 60 s cap in case loading never
            // finishes (network down) so the map cannot stay at full rate forever.
            if (Overlays.AnimationActive) _lastActivity = _clock.Elapsed.TotalSeconds;      // a playing animation is activity
            double idleFor = _clock.Elapsed.TotalSeconds - _lastActivity;
            if (idleFor >= IdleSlowSeconds && (_firstLoadDone || idleFor >= 60.0)) EnterIdle();
        }

        private void EnterIdle()
        {
            if (_idleMode || !_renderHooked) return;
            UnhookRendering();
            _idleMode = true;
            if (_idleTimer == null)
            {
                _idleTimer = new DispatcherTimer();
                _idleTimer.Tick += IdleTimer_Tick;
            }
            _idleTimer.Interval = TimeSpan.FromMilliseconds(200);
            _idleTimer.Start();
            try { Terrain3DLauncher.SetThrottled(_host, true); } catch { }
            Terrain3DLog.Write("idle: no input for " + IdleSlowSeconds + " s -> 5 fps");
        }

        private void ExitIdle()
        {
            if (!_idleMode) return;
            _idleMode = false;
            if (_idleTimer != null) _idleTimer.Stop();
            if (_host != null) { try { Terrain3DLauncher.SetThrottled(_host, false); } catch { } }
            if (_host != null && !_paused && !_destroyed) HookRendering();
            Terrain3DLog.Write("idle: activity -> full frame rate");
        }

        private void IdleTimer_Tick(object sender, object e)
        {
            if (_paused || _destroyed || _host == null) { _idleTimer.Stop(); _idleMode = false; return; }
            double now = _clock.Elapsed.TotalSeconds;
            double idle = now - _lastActivity;
            // Tiles still arriving: stay at 5 fps (a texture showing up 200 ms late is not noticeable).
            // Only a fully settled picture drops to 2 fps.
            bool loading = now - _lastBusy < 2.0;
            bool slower = idle >= IdleSlowerSeconds && !loading;
            if (slower && _idleTimer.Interval.TotalMilliseconds < 400)
            {
                _idleTimer.Interval = TimeSpan.FromMilliseconds(500);
                Terrain3DLog.Write("idle: settled -> 2 fps");
            }
            else if (!slower && _idleTimer.Interval.TotalMilliseconds > 400)
            {
                _idleTimer.Interval = TimeSpan.FromMilliseconds(200);
                Terrain3DLog.Write("idle: loading -> 5 fps");
            }
            RenderOnce();
        }

        private void RenderOnce()
        {
            if (_paused || _destroyed || _host == null) return;
            if (_scene == null) return;            // nothing to draw until the terrain around the centre is loaded
            ApplyView();

            try
            {
                Terrain3DLauncher.RenderFrame(_host, _camera, Is3D ? TiltedExaggeration : 1f);
            }
            catch (Exception ex)
            {
                // A render failure would otherwise repeat sixty times a second.
                Terrain3DLog.Write("MapSurface: render EXCEPTION " + ex);
                DestroyHost();
                return;
            }

            if (!_firstLoadDone) { try { _firstLoadDone = Terrain3DLauncher.IsLoaded(_host); } catch { } }
            bool busy = false;
            try { busy = Terrain3DLauncher.IsBusy(_host); } catch { }
            // Loading alone does NOT restore full rate (only input does): it just keeps the idle timer at 5 fps instead of 2.
            if (busy) _lastBusy = _clock.Elapsed.TotalSeconds;
            PublishLoading(!_firstLoadDone || busy);
        }

        /// <summary>Tells the spinner whether the map is still loading. Only a change is published.</summary>
        private void PublishLoading(bool loading)
        {
            if (loading == _loadingPublished) return;
            _loadingPublished = loading;
            _bus.Publish(new MapLoadingChanged { Loading = loading });
        }
    }
}
