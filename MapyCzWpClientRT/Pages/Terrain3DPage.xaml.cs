using System;
using System.Diagnostics;
using Windows.Graphics.Display;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;
using Windows.UI;
using Windows.UI.Xaml.Navigation;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Platform;
using MapyCzWpClientRT.Terrain3D;

namespace MapyCzWpClientRT.Pages
{
    /// <summary>
    /// 3D terrain test scene (developer experiment, reached from the bottom of Settings).
    /// Loads the 3x3 block of terrain-v1 elevation tiles around a fixed point on a background
    /// thread, builds the mesh and POI billboards there, then uploads and renders it with an
    /// orbit camera. Touches nothing in MapView / MapProjection / any map module.
    ///
    /// THREADING, the part this platform punishes: every D3D call - device creation, buffer
    /// upload, drawing, disposal - happens on the UI thread. Background work is CPU and network
    /// only (TerrainSceneLoader), and its result is dropped if the page has been left. With no
    /// native GPU work ever running off-thread, leaving the page has nothing to race, unlike the
    /// map's renderer (see MapView.TryNavigate for that story).
    ///
    /// SharpDX is only ever reached through Terrain3DLauncher (host held as object) so a SharpDX
    /// load failure becomes a status message instead of a process-killing JIT-time exception.
    /// </summary>
    public sealed partial class Terrain3DPage : Page
    {
        // Chopok, Low Tatras - the user's chosen test location.
        private const double StartLat = 48.9434633;
        private const double StartLon = 19.5905978;

        private object _host;
        private TerrainScene _scene;
        private readonly TerrainCameraState _camera = new TerrainCameraState();
        private float _exaggeration = 1.5f;
        private float _curvature = 1f;      // 1 = real Earth

        private bool _leaving;
        private bool _loadStarted;
        private bool _renderHooked;
        private string _loadStatus = "";
        private string _hostStatus = "";
        private string _timings = "";

        private readonly Stopwatch _fpsClock = Stopwatch.StartNew();
        private double _fpsWindowStart;
        private int _fpsFrames;
        private double _fps;

        public Terrain3DPage()
        {
            InitializeComponent();
            Layers.StyleSelected += Layers_StyleSelected;
            Layers.Mode3DChanged += Layers_Mode3DChanged;
            Layers.Is3D = true;
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            Terrain3DLog.Reset();
            Terrain3DLog.Write("OnNavigatedTo (loadStarted=" + _loadStarted + ")");
            _leaving = false;
            _loaded = false;
            if (!_loadStarted)
            {
                _loadStarted = true;
                var ignored = LoadSceneAsync();
            }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            Terrain3DLog.Write("OnNavigatedFrom - disposing host");
            _leaving = true;
            DestroyHost();
        }

        private async System.Threading.Tasks.Task LoadSceneAsync()
        {
            try
            {
                TerrainScene scene = await TerrainSceneLoader.LoadAsync(StartLat, StartLon, PostStatus);
                Terrain3DLog.Write("LoadAsync continuation reached the UI thread (scene " + (scene != null ? "ok" : "NULL") +
                                   ", leaving=" + _leaving + ", host " + (_host != null ? "ready" : "not ready yet") + ")");
                if (_leaving) return;

                if (scene == null)
                {
                    _loadStatus = "No elevation data could be loaded (check the proxy setting).";
                    UpdateStatus();
                    return;
                }

                _scene = scene;
                _timings = scene.Timings ?? "";
                _camera.TargetX = 0;
                _camera.TargetZ = 0;
                _camera.YawDegrees = 0;
                _camera.PitchDegrees = PitchSlider.Value;
                _camera.Distance = 7000;
                _camera.Clamp();

                _loadStatus = "Elevation " + Math.Round(scene.Field.MinElevation) + "-" + Math.Round(scene.Field.MaxElevation) +
                              " m, " + scene.TilesLoaded + "/" + (TerrainSceneLoader.TilesAcross * TerrainSceneLoader.TilesAcross) + " tiles" +
                              (scene.PoiNote != null ? ", " + scene.PoiNote : "");

                if (_host != null) UploadScene();
                UpdateStatus();
                // Stage 1: the terrain streams as a quadtree inside the renderer (ramp colours only).
                // The fixed 3x3 map drape and the distant rings it replaced (StartDrape/StartRings)
                // are no longer started; per-node map textures come in Stage 2.
            }
            catch (Exception ex)
            {
                Terrain3DLog.Write("LoadSceneAsync EXCEPTION " + ex);
                _loadStatus = "Load failed: " + ex.GetType().Name + ": " + ex.Message;
                UpdateStatus();
            }
        }

        /// <summary>Second phase, after the bare terrain is already on screen: render/fetch the 2D map
        /// tiles for each chunk in the background and hand each finished mosaic to the GPU as it
        /// arrives (chunks pop from the colour ramp to the map one by one), then the place names.
        /// Results are stored on the scene as well, so a device re-creation can re-upload them.
        /// Deliberately NOT cancelled by leaving the page: it only fills CPU arrays and the tile
        /// disk cache, so finishing is harmless and warms the cache for the next visit.</summary>
        private void StartDrape(TerrainScene scene)
        {
            scene.TileTextures = new TerrainTexture[scene.Chunks.Count * 4];
            var ignored = TerrainDrapeLoader.RunAsync(
                scene,
                () => !ReferenceEquals(_scene, scene),
                (slot, texture) =>
                {
                    // Not a dispatcher post per tile: a burst of those drained back-to-back and
                    // starved rendering (1.5 fps for a second). Queued instead, and OnRendering
                    // uploads a few ms worth per frame.
                    _uploadQueue.Enqueue(() =>
                    {
                        scene.TileTextures[slot] = texture;
                        if (_host == null || !ReferenceEquals(_scene, scene)) return;
                        try { Terrain3DLauncher.SetTileTexture(_host, slot, texture); }
                        catch (Exception ex) { Terrain3DLog.Write("SetTileTexture EXCEPTION " + ex); }
                    });
                },
                labels =>
                {
                    var ui = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        scene.PlaceLabels = labels;
                        if (_host == null || !ReferenceEquals(_scene, scene)) return;
                        try { Terrain3DLauncher.SetPlaceLabels(_host, labels); }
                        catch (Exception ex) { Terrain3DLog.Write("SetPlaceLabels EXCEPTION " + ex); }
                    });
                },
                PostStatus);
        }

        /// <summary>Third phase: the distant coarse terrain (z11, z9). Each ring is added to the scene
        /// and, if the GPU side exists, uploaded as it arrives. Like the drape it is not cancelled
        /// by leaving the page.</summary>
        private void StartRings(TerrainScene scene)
        {
            var ignored = TerrainRingLoader.RunAsync(
                scene,
                () => !ReferenceEquals(_scene, scene),
                ring =>
                {
                    var ui = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        scene.Rings.Add(ring);
                        if (_host == null || !ReferenceEquals(_scene, scene)) return;
                        try { Terrain3DLauncher.AddRing(_host, ring); }
                        catch (Exception ex) { Terrain3DLog.Write("AddRing EXCEPTION " + ex); }
                    });
                },
                PostStatus);
        }

        private void Mode2D_Changed(object sender, RoutedEventArgs e)
        {
            MarkActive();
            bool on = Mode2DBox.IsChecked == true;
            _camera.Orthographic = on;
            // Back to 3D: the camera was forced to 90 degrees, so restore what the slider says.
            if (!on && PitchSlider != null) _camera.PitchDegrees = PitchSlider.Value;
            if (PitchSlider != null) PitchSlider.IsEnabled = !on;
            if (ExaggerationSlider != null) ExaggerationSlider.IsEnabled = !on;
            if (CurvatureSlider != null) CurvatureSlider.IsEnabled = !on;
            UpdateModeIcon();
        }

        // Spots for comparing the old 2D map with this renderer: name, old-2D zoom, lat, lon.
        private static readonly object[][] JumpSpots =
        {
            new object[] { "Chopok", 14, 48.951016, 19.592947 },
            new object[] { "Jasna jih", 15, 48.964866, 19.585616 },
            new object[] { "Haj ve Slezsku", 15, 49.9009, 18.0933 },
            new object[] { "HVS", 17, 49.8975354, 18.093335 },
            new object[] { "Ostrava", 13, 49.830243, 18.198423 },
            new object[] { "Poruba", 15, 49.831969, 18.165618 },
        };
        private int _jumpIndex;

        /// <summary>Top-down camera onto the next spot, scaled so one map tile pixel is one screen pixel at the
        /// given old-2D zoom (the same scale the old renderer shows that zoom at).</summary>
        private void JumpButton_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
            if (_scene == null || _scene.Field == null) return;
            object[] spot = JumpSpots[_jumpIndex];
            _jumpIndex = (_jumpIndex + 1) % JumpSpots.Length;
            string name = (string)spot[0];
            int zoom = (int)spot[1];
            double lat = (double)spot[2], lon = (double)spot[3];
            try
            {
                double x, z, ax, az, bx, bz;
                _scene.Field.LatLonToLocal(lat, lon, out x, out z);
                _scene.Field.TileToLocal(zoom, 0, 0, out ax, out az);
                _scene.Field.TileToLocal(zoom, 1, 0, out bx, out bz);
                double tileMeters = Math.Sqrt((bx - ax) * (bx - ax) + (bz - az) * (bz - az));
                double tilePx = Math.Round(MapRender.Render.TileRenderer.OutputSize * MapyCzWpClientRT.Core.TileScaleSettings.Load());
                double mpp = tileMeters / tilePx;                                   // ground metres per screen pixel
                double scale = Math.Max(1.0, DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel);
                double heightPx = ScenePanel.ActualHeight * scale;
                if (Mode2DBox.IsChecked != true) Mode2DBox.IsChecked = true;
                _camera.TargetX = x; _camera.TargetZ = z;
                _camera.YawDegrees = 0;
                _camera.Distance = mpp * heightPx / (2.0 * Math.Tan(TerrainCameraState.FovDegrees * Math.PI / 360.0));
                _camera.Clamp();
                JumpButton.Content = name + " Z" + zoom;
                Terrain3DLog.Write("jump: " + name + " Z" + zoom + " " + lat + ", " + lon + " -> local " + x.ToString("0") + ", " + z.ToString("0") +
                                   ", " + mpp.ToString("0.000") + " m/px, distance " + _camera.Distance.ToString("0") + " m");
            }
            catch (Exception ex) { Terrain3DLog.Write("jump EXCEPTION " + ex); }
        }

        private void Layers_Mode3DChanged(bool on3D)
        {
            Mode2DBox.IsChecked = !on3D;
        }

        private bool _styleSwitching;

        /// <summary>The user picked another map style: make sure its style file is on the phone (downloaded the first time),
        /// then select it and restart the map streaming with it. A style that cannot be fetched is not selected.</summary>
        private async void Layers_StyleSelected(MapStyleInfo style)
        {
            if (_styleSwitching) return;
            _styleSwitching = true;
            try
            {
                Layers.SetStatus(Loc.S("MapLayers_Downloading", "Stahuji styl..."));
                bool ok = await System.Threading.Tasks.Task.Run(() => MapStyleSettings.EnsureInstalled(style));
                if (!ok) { Layers.SetStatus(Loc.S("MapLayers_Failed", "Styl se nepodařilo stáhnout.")); return; }
                MapStyleSettings.SetCurrent(style);
                if (_host != null) Terrain3DLauncher.ReloadMap(_host);
                Layers.Refresh();
                Layers.SetStatus(null);
                Layers.Collapse();
                Terrain3DLog.Write("style switched to " + style.Id);
            }
            catch (Exception ex)
            {
                Terrain3DLog.Write("style switch EXCEPTION " + ex);
                Layers.SetStatus(ex.GetType().Name);
            }
            finally { _styleSwitching = false; }
        }

        private void UpdateModeIcon()
        {
            Layers.Is3D = !_camera.Orthographic;
        }

        private void InfoBox_Changed(object sender, RoutedEventArgs e)
        {
            if (StatusBorder == null || InfoBox == null) return;
            StatusBorder.Visibility = InfoBox.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        private void DrawOptions_Changed(object sender, RoutedEventArgs e)
        {
            MarkActive();
            ApplyDrawOptions();
        }

        private void ApplyDrawOptions()
        {
            if (_host == null || DrapeBox == null || PlaceNamesBox == null) return;
            try { Terrain3DLauncher.SetDrawOptions(_host, DrapeBox.IsChecked == true, PlaceNamesBox.IsChecked == true, _curvature); }
            catch (Exception ex) { Terrain3DLog.Write("SetDrawOptions EXCEPTION " + ex); }
        }

        private void PostStatus(string message)
        {
            // Called from background threads.
            long postedAt = Terrain3DLog.ElapsedMs;
            var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                // How long this update sat in the UI thread's queue. A large number here means the
                // UI thread was busy (not that the work was slow) - the on-screen text lags the
                // real progress by exactly this much.
                long lag = Terrain3DLog.ElapsedMs - postedAt;
                if (lag > 150) Terrain3DLog.Write("status '" + message + "' delivered after " + lag + " ms in the UI queue (UI thread was busy)");
                if (_leaving) return;
                _loadStatus = message;
                UpdateStatus();
            });
        }

        // ---- device lifecycle ------------------------------------------------------------

        private void ScenePanel_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_leaving) return;
            if (e.NewSize.Width < 2 || e.NewSize.Height < 2) return;
            Terrain3DLog.Write("ScenePanel.SizeChanged -> " + e.NewSize.Width + "x" + e.NewSize.Height + " DIP");
            CreateHost();
        }

        private void CreateHost()
        {
            DestroyHost();

            double scale = Math.Max(1.0, DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel);
            int pw = (int)Math.Round(ScenePanel.ActualWidth * scale);
            int ph = (int)Math.Round(ScenePanel.ActualHeight * scale);

            Terrain3DLog.Write("CreateHost begin (UI thread): " + pw + "x" + ph + " px, scale " + scale);
            long hostStart = Terrain3DLog.ElapsedMs;
            try
            {
                _host = Terrain3DLauncher.TryCreate(ScenePanel, pw, ph, Terrain3DLog.Write);
                _hostStatus = Terrain3DLauncher.Describe(_host);
                Terrain3DLog.Write("CreateHost done in " + (Terrain3DLog.ElapsedMs - hostStart) + " ms - the UI thread was blocked for that long");
                try { Terrain3DLauncher.SetUiScale(_host, (float)scale); } catch { }
                ApplyDrawOptions();
                if (_scene != null) UploadScene();

                CompositionTarget.Rendering += OnRendering;
                _renderHooked = true;
            }
            catch (Exception ex)
            {
                Terrain3DLog.Write("CreateHost EXCEPTION " + ex);
                _host = null;
                _hostStatus = "3D init failed: " + ex.GetType().Name + ": " + ex.Message;
            }
            UpdateStatus();
        }

        private void UploadScene()
        {
            Terrain3DLog.Write("UploadScene begin (UI thread): GPU buffers, icon textures, Direct2D label textures");
            long uploadStart = Terrain3DLog.ElapsedMs;
            try
            {
                Terrain3DLauncher.SetScene(_host, _scene);
                _hostStatus = Terrain3DLauncher.Describe(_host);
                Terrain3DLog.Write("UploadScene done in " + (Terrain3DLog.ElapsedMs - uploadStart) + " ms - the UI thread was blocked for that long");
            }
            catch (Exception ex)
            {
                Terrain3DLog.Write("UploadScene EXCEPTION " + ex);
                _hostStatus = "Scene upload failed: " + ex.GetType().Name + ": " + ex.Message;
            }
        }

        private void DestroyHost()
        {
            if (_idleTimer != null) _idleTimer.Stop();
            _idleMode = false;
            if (_renderHooked)
            {
                CompositionTarget.Rendering -= OnRendering;
                _renderHooked = false;
            }
            if (_host != null)
            {
                try { Terrain3DLauncher.Dispose(_host); } catch { }
                _host = null;
            }
        }

        // ---- per-frame -------------------------------------------------------------------

        private bool _firstFrameLogged;
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _uploadQueue = new System.Collections.Concurrent.ConcurrentQueue<Action>();

        // ---- idle throttle ----
        // Nothing moving and nothing loading: stop the per-vsync loop and redraw from a slow timer
        // (5 fps after 10 s, 2 fps after 20 s) to save battery and heat. Any touch or control change,
        // or the renderer reporting new data, returns to full rate immediately.
        private const double IdleSlowSeconds = 10, IdleSlowerSeconds = 20;
        private readonly Stopwatch _activityClock = Stopwatch.StartNew();
        private double _lastActivity, _lastBusy;
        private DispatcherTimer _idleTimer;
        private bool _idleMode, _loaded;

        private void MarkActive()
        {
            _lastActivity = _activityClock.Elapsed.TotalSeconds;
            if (_idleMode) ExitIdle();
        }

        private void EnterIdle()
        {
            if (_idleMode || !_renderHooked) return;
            CompositionTarget.Rendering -= OnRendering;
            _renderHooked = false;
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
            if (_host != null && !_leaving && !_renderHooked)
            {
                CompositionTarget.Rendering += OnRendering;
                _renderHooked = true;
            }
            Terrain3DLog.Write("idle: activity -> full frame rate");
        }

        private void IdleTimer_Tick(object sender, object e)
        {
            if (_leaving || _host == null) { _idleTimer.Stop(); _idleMode = false; return; }
            double now = _activityClock.Elapsed.TotalSeconds;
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

        private void OnRendering(object sender, object e)
        {
            RenderOnce();
            if (_idleMode || _leaving || _host == null) return;
            // Never throttle during the first load (the scene is still filling in); a 60 s cap in case
            // loading never finishes (network down) so the page cannot stay at full rate forever.
            double idleFor = _activityClock.Elapsed.TotalSeconds - _lastActivity;
            if (idleFor >= IdleSlowSeconds && (_loaded || idleFor >= 60.0)) EnterIdle();
        }

        private void RenderOnce()
        {
            if (_leaving || _host == null) return;
            if (!_firstFrameLogged) { _firstFrameLogged = true; Terrain3DLog.Write("first Rendering frame"); MarkActive(); }

            // Texture uploads: at least one per frame, then more only while under ~6 ms.
            if (!_uploadQueue.IsEmpty)
            {
                var sw = Stopwatch.StartNew();
                Action upload;
                while (_uploadQueue.TryDequeue(out upload))
                {
                    upload();
                    if (sw.ElapsedMilliseconds >= 6) break;
                }
            }

            try
            {
                Terrain3DLauncher.RenderFrame(_host, _camera, _camera.Orthographic ? 1f : _exaggeration);
            }
            catch (Exception ex)
            {
                // A render failure would otherwise repeat sixty times a second.
                DestroyHost();
                _hostStatus = "Render failed: " + ex.GetType().Name + ": " + ex.Message;
                UpdateStatus();
                return;
            }

            if (!_loaded) { try { _loaded = Terrain3DLauncher.IsLoaded(_host); } catch { } }
            bool busy = false;
            try { busy = Terrain3DLauncher.IsBusy(_host); } catch { }
            // Loading alone does NOT restore full rate (only input does): it just keeps the idle
            // timer at 5 fps instead of 2.
            if (busy || !_uploadQueue.IsEmpty) _lastBusy = _activityClock.Elapsed.TotalSeconds;

            _fpsFrames++;
            double now = _fpsClock.Elapsed.TotalSeconds;
            if (now - _fpsWindowStart >= 1.0)
            {
                _fps = _fpsFrames / (now - _fpsWindowStart);
                Terrain3DLog.Write("fps " + Math.Round(_fps, 1) + " (" + _fpsFrames + " frames)");
                _fpsFrames = 0;
                _fpsWindowStart = now;
                UpdateStatus();
            }
        }

        private void UpdateStatus()
        {
            string cam = _scene != null
                ? "\nyaw " + Math.Round(_camera.YawDegrees) + "  pitch " + Math.Round(_camera.PitchDegrees) +
                  "  dist " + Math.Round(_camera.Distance) + " m"
                : "";
            string tree = "";
            if (_host != null)
            {
                try { tree = Terrain3DLauncher.TreeStats(_host); } catch { }
                if (tree.Length > 0)
                {
                    tree = "\n" + tree;
                    Terrain3DLog.Write(tree.Trim());
                }
            }
            StatusText.Text = (_fps > 0 ? Math.Round(_fps) + " fps  " : "") + _hostStatus + "\n" + _loadStatus + cam + tree +
                              (_timings.Length > 0 ? "\n" + _timings : "") +
                              (_lastTapReport != null ? "\n" + _lastTapReport : "");
        }

        // ---- input -----------------------------------------------------------------------

        private void InputLayer_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            MarkActive();
            if (_scene == null) return;

            // Translation is in DIPs, so the viewport height must be too - units cancel in
            // PanByPixels as long as both agree.
            if (_touchCount < 2)
            {
                _twoFingerMode = TwoFingerMode.Undecided;
                _gestureDy = _gestureTwist = _gestureSpread = 0;
                _camera.PanByPixels(e.Delta.Translation.X, e.Delta.Translation.Y, ScenePanel.ActualHeight);
                if (Math.Abs(e.Delta.Scale - 1.0) > 0.001) _camera.Distance /= e.Delta.Scale;
                _camera.YawDegrees -= e.Delta.Rotation;
            }
            else
            {
                // Two fingers: tilt (both move up/down together), or pinch/twist - decided once, from the
                // first clear movement, then kept for the rest of the gesture so a sloppy pinch cannot
                // tilt and a tilt cannot zoom.
                if (_twoFingerMode == TwoFingerMode.Undecided)
                {
                    _gestureDy += e.Delta.Translation.Y;
                    _gestureTwist += e.Delta.Rotation;
                    _gestureSpread += Math.Log(Math.Max(0.01, e.Delta.Scale));
                    if (Math.Abs(_gestureTwist) > 4.0 || Math.Abs(_gestureSpread) > 0.06) _twoFingerMode = TwoFingerMode.PinchTwist;
                    else if (Math.Abs(_gestureDy) > 14.0) _twoFingerMode = TwoFingerMode.Tilt;
                    if (_twoFingerMode != TwoFingerMode.Undecided) Terrain3DLog.Write("two-finger gesture -> " + _twoFingerMode);
                    e.Handled = true;
                    return;     // nothing moves until decided (a few frames)
                }

                if (_twoFingerMode == TwoFingerMode.Tilt)
                {
                    // Fingers up = tilt toward the horizon (lower pitch), like pushing the map away.
                    if (!_camera.Orthographic)
                    {
                        double pitch = _camera.PitchDegrees + e.Delta.Translation.Y * 0.25;
                        _camera.PitchDegrees = Math.Max(TerrainCameraState.MinPitch, Math.Min(TerrainCameraState.MaxPitch, pitch));
                        if (PitchSlider != null) PitchSlider.Value = _camera.PitchDegrees;
                    }
                }
                else
                {
                    if (Math.Abs(e.Delta.Scale - 1.0) > 0.001) _camera.Distance /= e.Delta.Scale;
                    _camera.YawDegrees -= e.Delta.Rotation;
                }
            }

            _camera.Clamp();
            e.Handled = true;
        }

        private TerrainPickInfo _picked;
        private string _lastTapReport;

        /// <summary>How far from a target a fingertip may land and still pick it. A fingertip
        /// covers ~9 mm, about 27 DIP radius; the targets themselves are far smaller than that.</summary>
        private const double TapRadiusDip = 32;

        // Raw touch pipeline, logged only: if a tap "does nothing", these show whether the finger
        // ever reached the page at all, and whether it turned into a Tapped or a manipulation.
        private enum TwoFingerMode { Undecided, Tilt, PinchTwist }
        private TwoFingerMode _twoFingerMode;
        private double _gestureDy, _gestureTwist, _gestureSpread;
        private int _touchCount;

        private void InputLayer_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            MarkActive();
            _touchCount++;
            if (_touchCount == 2) { _twoFingerMode = TwoFingerMode.Undecided; _gestureDy = _gestureTwist = _gestureSpread = 0; }
            var p = e.GetCurrentPoint(InputLayer).Position;
            Terrain3DLog.Write("pointer pressed at " + Math.Round(p.X) + "," + Math.Round(p.Y));
        }

        private void InputLayer_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_touchCount > 0) _touchCount--;
            var p = e.GetCurrentPoint(InputLayer).Position;
            Terrain3DLog.Write("pointer released at " + Math.Round(p.X) + "," + Math.Round(p.Y));
        }

        private void InputLayer_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
        {
            MarkActive();
            Terrain3DLog.Write("manipulation started");
        }

        private void InputLayer_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
        {
            _touchCount = 0;            // safety net in case a pointer-up was swallowed
            _twoFingerMode = TwoFingerMode.Undecided;
            MarkActive();
            Terrain3DLog.Write("manipulation completed (total translation " + Math.Round(e.Cumulative.Translation.X) + "," +
                               Math.Round(e.Cumulative.Translation.Y) + ", scale " + Math.Round(e.Cumulative.Scale, 2) +
                               ", rotation " + Math.Round(e.Cumulative.Rotation, 1) + ")");
        }

        /// <summary>Taps resolve against last frame's billboards in PHYSICAL pixels (the swap
        /// chain's space), so the DIP position is scaled up first. The padding makes a fingertip
        /// forgiving: an icon is only ~30 px across.</summary>
        private void InputLayer_Tapped(object sender, TappedRoutedEventArgs e)
        {
            MarkActive();
            if (Layers.IsOpen) { Layers.Collapse(); return; }
            if (_host == null || _scene == null) return;

            var position = e.GetPosition(InputLayer);
            double scale = Math.Max(1.0, DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel);
            Terrain3DLog.Write("Tapped at " + Math.Round(position.X) + "," + Math.Round(position.Y) + " DIP (scale " + scale + ")");

            TerrainPickInfo hit = null;
            try { hit = Terrain3DLauncher.Pick(_host, (float)(position.X * scale), (float)(position.Y * scale), (float)(TapRadiusDip * scale)); }
            catch (Exception ex)
            {
                hit = null;
                Terrain3DLog.Write("Pick EXCEPTION " + ex);
            }
            string report = null;
            try { report = Terrain3DLauncher.LastPickReport(_host); } catch { }
            Terrain3DLog.Write("Pick -> " + (hit != null ? "'" + hit.Title + "'" : "nothing") + " | " + report);
            _lastTapReport = report;
            UpdateStatus();

            _picked = hit;
            if (hit == null)
            {
                PickCard.Visibility = Visibility.Collapsed;
                return;
            }

            PickTitle.Text = hit.Title ?? "";
            PickSubtitle.Text = hit.Subtitle ?? "";
            // A summit label has no place page behind it - only real POIs can be opened.
            PickOpenButton.Visibility = hit.IsPeak ? Visibility.Collapsed : Visibility.Visible;
            PickCard.Visibility = Visibility.Visible;
        }

        private void PickOpenButton_Click(object sender, RoutedEventArgs e)
        {
            TerrainPickInfo picked = _picked;
            if (picked == null || picked.IsPeak) return;

            var args = new PlaceNavigationArgs
            {
                PoiId = picked.PoiId,
                Title = picked.Title,
                Source = picked.Source,
                Lat = picked.Lat,
                Lon = picked.Lon,
            };
            // Posted, not navigated inline - see wp81-navigate-from-input-handler.
            var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                Frame?.Navigate(typeof(PlacePage), args);
            });
        }

        private void PitchSlider_ValueChanged(object sender, Windows.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            MarkActive();
            _camera.PitchDegrees = e.NewValue;
        }

        private void CurvatureSlider_ValueChanged(object sender, Windows.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            MarkActive();
            _curvature = (float)e.NewValue;
            if (CurvatureLabel != null)
                CurvatureLabel.Text = "Curve x" + Math.Round(e.NewValue, 1).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            ApplyDrawOptions();
        }

        private void ExaggerationSlider_ValueChanged(object sender, Windows.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            MarkActive();
            _exaggeration = (float)e.NewValue;
            if (ExaggerationLabel != null)
                ExaggerationLabel.Text = "Height x" + Math.Round(e.NewValue, 1).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
