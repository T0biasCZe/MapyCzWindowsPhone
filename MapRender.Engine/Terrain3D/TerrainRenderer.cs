using System;
using System.Collections.Generic;
using System.Diagnostics;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using MapyCzWpClientRT.Terrain3D.Gpu;
using MapyCzWpClientRT.Terrain3D.Layers;
using Device = SharpDX.Direct3D11.Device;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>
    /// The 3D map's renderer, and only the coordinator: it owns the device context, the depth buffer, the per-frame
    /// camera maths and the ordered list of <see cref="IRenderLayer"/>s, and draws them into whatever RenderTargetView it
    /// is handed. Everything that appears on the map is a layer (terrain, POI icons and lines, summit labels, map text;
    /// later GPS marker, routes, models, buildings, lifts), created here and added with <see cref="AddLayer"/>; a new
    /// feature never touches this class.
    ///
    /// Shaders are compiled at runtime (*_level_9_3), so an HLSL typo shows up as an exception on first construction.
    /// All GPU work happens on the thread that calls it (the UI thread) - see Terrain3DPage.
    /// </summary>
    internal sealed class TerrainRenderer : IDisposable
    {
        /// <summary>Sky colour AND fog colour, so distant terrain fades into the background instead of ending at a hard edge.</summary>
        public static readonly Color4 SkyColor = new Color4(0.62f, 0.75f, 0.88f, 1f);

        // Colour ramp range, absolute and fixed (not the scene's own min/max): the near terrain must not change colour
        // when more of the world arrives.
        private const float RampMinElevation = 250f;
        private const float RampMaxElevation = 2400f;

        private sealed class LayerSlot
        {
            public IRenderLayer Layer;
            public double UpdateMs, DrawMs;     // accumulated since the last report
        }

        private readonly GpuContext _gpu;
        private readonly FrameInfo _frame = new FrameInfo();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<LayerSlot> _slots = new List<LayerSlot>();       // in the order added: Update order
        private readonly List<LayerSlot> _drawOrder = new List<LayerSlot>();   // by pass, then order: Draw order

        private readonly MapTextureManager _maps;
        private readonly PickingService _picking = new PickingService();
        private readonly BillboardPipeline _billboards;
        private readonly TerrainLayer _terrain;
        private readonly PoiLayer _poi;
        private readonly PolylineLayer _lines;
        private readonly MarkerLayer _markers;
        private readonly ModelLayer _models;
        private readonly TextLayer _text;

        private SceneInfo _scene;
        private Texture2D _depthTexture;
        private DepthStencilView _depthView;
        private int _depthWidth, _depthHeight;
        private bool _throttled;
        private float _uiScale = 2f;
        private int _statFrames;
        private string _stats = "";

        /// <summary>1 = real Earth curvature; the page slider scales it.</summary>
        public float Curvature = 1f;

        public TerrainRenderer(Device device, DeviceContext context)
        {
            Terrain3DLog.Write("TerrainRenderer ctor: creating the GPU context and layers");
            _gpu = new GpuContext(device, context);
            _maps = new MapTextureManager(_gpu);
            _billboards = new BillboardPipeline(_gpu);

            _terrain = new TerrainLayer(_gpu, _maps);
            _poi = new PoiLayer(_gpu, _billboards, _picking);
            _lines = new PolylineLayer(_gpu);
            var peaks = new PeakLabelLayer(_gpu, _billboards, _picking);
            _markers = new MarkerLayer(_gpu, _billboards, _picking);
            _models = new ModelLayer(_gpu);
            _markers.Models = _models;
            _models.Picking = _picking;
            _text = new TextLayer(_gpu, _maps, _picking);       // last: its obstacles are everything tappable on screen
            // Update order = this order: the POI layer publishes its lines before the line layer reads them, and every
            // layer that registers tappable things comes before the text layer.
            AddLayer(_terrain);
            AddLayer(_poi);
            AddLayer(_lines);
            AddLayer(_models);
            AddLayer(peaks);
            AddLayer(_markers);
            AddLayer(_text);
        }

        // ---- layers ----

        /// <summary>Adds a layer. It gets the current scene at once if there is one. Update runs in the order layers were added,
        /// Draw in pass order.</summary>
        public void AddLayer(IRenderLayer layer)
        {
            var slot = new LayerSlot { Layer = layer };
            _slots.Add(slot);
            int at = _drawOrder.Count;
            while (at > 0 && Compare(_drawOrder[at - 1].Layer, layer) > 0) at--;
            _drawOrder.Insert(at, slot);
            if (_scene != null) layer.SetScene(_scene);
        }

        public void RemoveLayer(IRenderLayer layer)
        {
            _slots.RemoveAll(s => s.Layer == layer);
            _drawOrder.RemoveAll(s => s.Layer == layer);
            layer.ReleaseScene();
        }

        private static int Compare(IRenderLayer a, IRenderLayer b)
        {
            int c = ((int)a.Pass).CompareTo((int)b.Pass);
            return c != 0 ? c : a.Order.CompareTo(b.Order);
        }

        // ---- options and state the page reads ----

        public bool DrapeEnabled { get { return _terrain.DrapeEnabled; } set { _terrain.DrapeEnabled = value; } }

        /// <summary>Relief shading of the draped map (the old 2D map's hillshade). Off = the flat map colours.</summary>
        public bool ShadingEnabled = true;
        public bool PlaceNamesEnabled { get { return _text.Enabled; } set { _text.Enabled = value; } }
        public bool PoiEnabled { get { return _poi.Enabled; } set { _poi.Enabled = value; } }

        /// <summary>Only POIs whose type id passes are shown (null = all); see <see cref="PoiCategories"/>. Render thread.</summary>
        public Func<long, bool> PoiTypeFilter { get { return _poi.TypeFilter; } set { _poi.TypeFilter = value; } }

        /// <summary>The POI types that arrived so far (thread-safe).</summary>
        public PoiTypeStats PoiTypes { get { return _poi.TypeStats; } }

        /// <summary>The sprites, markers and lines the host app wants on the map (see <see cref="OverlayModel"/>).</summary>
        public OverlayModel Overlays
        {
            set { _terrain.Model = value; _lines.Model = value; _models.Model = value; _markers.Model = value; _poi.Model = value; _picking.Overlays = value; }
        }

        /// <summary>Physical pixels per DIP, so map text is the size the 2D map shows it (set by the page).</summary>
        public float UiScale
        {
            get { return _uiScale; }
            set { _uiScale = value; if (_scene != null) _scene.UiScale = value; }
        }

        /// <summary>Set by the page while it redraws from its slow idle timer.</summary>
        public bool Throttled
        {
            get { return _throttled; }
            set { _throttled = value; _terrain.SetThrottled(value); }
        }

        /// <summary>The last frame changed or is about to change the picture (uploads, queued loads).</summary>
        public bool Busy
        {
            get
            {
                foreach (LayerSlot s in _slots) if (s.Layer.Busy) return true;
                return false;
            }
        }

        /// <summary>Latched: the first complete load has finished. Until then the page must not throttle.</summary>
        public bool FirstLoadDone { get { return _terrain.FirstLoadDone; } }

        public int TriangleCount { get { return _terrain.TriangleCount; } }
        public int BillboardCount { get { return _poi.DrawnCount; } }

        /// <summary>One status line: every layer's own numbers plus the CPU time per layer.</summary>
        public string TreeStats { get { return _stats; } }

        public string LastPickReport { get { return _picking.LastReport; } }

        public void ReportMeasuredFrame(double cpuMs, double gpuMs) { _terrain.ReportMeasuredFrame(cpuMs, gpuMs); }

        // ---- scene ----

        /// <summary>Hands a scene's CPU data to the layers (they create their GPU resources), replacing whatever was loaded
        /// before. UI thread only.</summary>
        public void SetScene(TerrainScene scene)
        {
            ReleaseScene();
            if (scene == null) return;
            var clock = Stopwatch.StartNew();
            _scene = new SceneInfo
            {
                Field = scene.Field,
                Tree = scene.Tree,
                Heights = scene.Tree != null ? (IHeightSource)scene.Tree : scene.Field,
                Peaks = scene.Peaks,
                UiScale = _uiScale,
            };
            if (_scene.Tree != null) _maps.Start(_scene.Field);
            foreach (LayerSlot s in _slots)
            {
                long t = Stopwatch.GetTimestamp();
                s.Layer.SetScene(_scene);
                Terrain3DLog.Write("SetScene: layer '" + s.Layer.Name + "' ready in " + ((Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency).ToString("0") + " ms");
            }
            Terrain3DLog.Write("SetScene: all layers ready in " + clock.ElapsedMilliseconds + " ms");
        }

        private void ReleaseScene()
        {
            foreach (LayerSlot s in _slots) s.Layer.ReleaseScene();
            _maps.Stop();
            _picking.Clear();
            _scene = null;
            _frame.Valid = false;
            _frame.Scene = null;
        }

        /// <summary>The map style changed: drop everything drawn from the old style (map textures, label placements, POIs) and
        /// start streaming again with whatever style is now selected. The terrain itself is untouched. UI thread, between frames.</summary>
        public void ReloadMap()
        {
            if (_scene == null || _scene.Tree == null) return;
            _maps.Restart(_scene.Field);
            foreach (LayerSlot s in _slots) s.Layer.OnMapReloaded();
            Terrain3DLog.Write("map reloaded for style " + MapyCzWpClientRT.Core.MapStyleSettings.Current.Id);
        }

        // ---- picking ----

        /// <summary>The target nearest to a tap (physical pixels) within the radius, using the frame that is on screen.</summary>
        public TerrainPickInfo Pick(float tapXPx, float tapYPx, float radiusPx)
        {
            return _picking.Pick(_frame, tapXPx, tapYPx, radiusPx);
        }

        /// <summary>Every visible target within the radius, nearest first (the POI chooser).</summary>
        public List<TerrainPickInfo> PickAll(float tapXPx, float tapYPx, float radiusPx)
        {
            return _picking.PickAll(_frame, tapXPx, tapYPx, radiusPx);
        }

        // ---- frame ----

        private void EnsureDepthBuffer(int width, int height)
        {
            if (_depthView != null && _depthWidth == width && _depthHeight == height) return;
            _depthView?.Dispose();
            _depthTexture?.Dispose();
            _depthTexture = new Texture2D(_gpu.Device, new Texture2DDescription
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.D24_UNorm_S8_UInt,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.DepthStencil,
            });
            _depthView = new DepthStencilView(_gpu.Device, _depthTexture);
            _depthWidth = width;
            _depthHeight = height;
        }

        /// <summary>Draws one frame into <paramref name="target"/> (already cleared by the caller). Does nothing visible
        /// until a scene has been set.</summary>
        public void Render(RenderTargetView target, int widthPx, int heightPx, TerrainCameraState camera, float exaggeration)
        {
            widthPx = Math.Max(1, widthPx);
            heightPx = Math.Max(1, heightPx);
            EnsureDepthBuffer(widthPx, heightPx);
            DeviceContext ctx = _gpu.Context;
            ctx.ClearDepthStencilView(_depthView, DepthStencilClearFlags.Depth | DepthStencilClearFlags.Stencil, 1.0f, 0);
            if (_scene == null) return;

            BeginFrame(camera, exaggeration, widthPx, heightPx);

            ctx.OutputMerger.SetRenderTargets(_depthView, target);
            ctx.Rasterizer.SetViewport(new Viewport(0, 0, widthPx, heightPx, 0f, 1f));
            ctx.Rasterizer.State = _gpu.Rasterizer;
            ctx.InputAssembler.PrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology.TriangleList;

            long freq = Stopwatch.Frequency;
            foreach (LayerSlot s in _slots)
            {
                long t = Stopwatch.GetTimestamp();
                s.Layer.Update(_frame);
                s.UpdateMs += (Stopwatch.GetTimestamp() - t) * 1000.0 / freq;
            }
            foreach (LayerSlot s in _drawOrder)
            {
                if (!s.Layer.Enabled) continue;
                long t = Stopwatch.GetTimestamp();
                s.Layer.Draw(_gpu, _frame);
                s.DrawMs += (Stopwatch.GetTimestamp() - t) * 1000.0 / freq;
            }

            if (++_statFrames >= 30) ReportStats();
        }

        /// <summary>Camera, matrices and the frame constants: everything the layers share for this frame.</summary>
        private void BeginFrame(TerrainCameraState camera, float exaggeration, int widthPx, int heightPx)
        {
            camera.Clamp();
            double ex, ey, ez, lx, ly, lz;
            camera.ComputeEye(_scene.Heights, exaggeration, out ex, out ey, out ez, out lx, out ly, out lz);

            Vector3 eye = new Vector3((float)ex, (float)ey, (float)ez);
            float aspect = (float)widthPx / heightPx;
            Matrix view, proj;
            float orthoPxPerMeter = 0f;
            if (camera.Orthographic)
            {
                // Straight down; screen-up is the compass bearing the camera looks toward.
                double yawRad = camera.YawDegrees * Math.PI / 180.0;
                view = Matrix.LookAtLH(eye, new Vector3((float)lx, (float)ly, (float)lz),
                                       new Vector3((float)Math.Sin(yawRad), 0f, (float)Math.Cos(yawRad)));
                float h = (float)(2.0 * camera.Distance * Math.Tan(TerrainCameraState.FovDegrees * Math.PI / 360.0));
                proj = Matrix.OrthoLH(h * aspect, h, 100f, 40000f * Math.Max(1f, exaggeration));
                orthoPxPerMeter = heightPx / h;
            }
            else
            {
                view = Matrix.LookAtLH(eye, new Vector3((float)lx, (float)ly, (float)lz), Vector3.UnitY);
                proj = Matrix.PerspectiveFovLH((float)(TerrainCameraState.FovDegrees * Math.PI / 180.0), aspect, FrameInfo.NearPlane, FrameInfo.FarPlane);
            }
            // Flat map in 2D: no fog (distance means nothing) and no Earth curvature.
            float curvature = camera.Orthographic ? 0f : Curvature;

            _frame.Scene = _scene;
            _frame.Camera = camera;
            _frame.Eye = eye;
            _frame.WidthPx = widthPx;
            _frame.HeightPx = heightPx;
            _frame.Exaggeration = exaggeration;
            _frame.Curvature = curvature;
            _frame.Ortho = camera.Orthographic;
            _frame.OrthoPxPerMeter = orthoPxPerMeter;
            _frame.FocalPx = (float)(heightPx / (2.0 * Math.Tan(TerrainCameraState.FovDegrees * Math.PI / 360.0)));
            _frame.NowMs = _clock.Elapsed.TotalMilliseconds;
            _frame.Throttled = _throttled;
            _frame.MapTileSize = _maps.TileSize;
            _frame.SetViewProj(view * proj);
            _frame.Valid = true;

            double yawR = camera.YawDegrees * Math.PI / 180.0;
            var constants = new FrameConstants
            {
                ViewProj = Matrix.Transpose(view * proj),
                CameraPos = eye,
                Exaggeration = exaggeration,
                SunDir = Vector3.Normalize(new Vector3(-0.45f, -0.65f, 0.55f)),
                FogDensity = camera.Orthographic ? 0f : 0.000015f,
                // Ambient + sun*cos: flat ground 0.88, a slope facing the sun at most ~1.08, shade 0.46.
                SunColor = new Vector3(0.62f, 0.58f, 0.50f),
                MinElev = RampMinElevation,
                AmbientColor = new Vector3(0.46f, 0.48f, 0.54f),
                MaxElev = RampMaxElevation,
                FogColor = new Vector3(SkyColor.Red, SkyColor.Green, SkyColor.Blue),
                Curvature = curvature,
                ViewportPx = new Vector2(widthPx, heightPx),
                TexRect = new Vector4((float)_scene.Field.MinX, (float)_scene.Field.MinZ, (float)_scene.Field.MaxX, (float)_scene.Field.MaxZ),
                ScreenAxes = new Vector4((float)Math.Cos(yawR), (float)-Math.Sin(yawR), (float)Math.Sin(yawR), (float)Math.Cos(yawR)),
                ShadeParams = ShadingEnabled ? TerrainShading.ParamsFor(_frame) : Vector4.Zero,
            };
            _gpu.BindFrameConstants(ref constants);
        }

        /// <summary>Every 30 frames: the layers' own lines plus how long each layer took on the CPU (Update + Draw, ms/frame).</summary>
        private void ReportStats()
        {
            double n = _statFrames;
            _statFrames = 0;
            var sb = new System.Text.StringBuilder();
            foreach (LayerSlot s in _slots)
            {
                string d = s.Layer.Describe();
                if (!string.IsNullOrEmpty(d)) { if (sb.Length > 0) sb.Append("; "); sb.Append(d); }
            }
            sb.Append("; layers ms/frame (update+draw):");
            foreach (LayerSlot s in _slots)
            {
                sb.Append(' ').Append(s.Layer.Name).Append(' ').Append((s.UpdateMs / n).ToString("0.0")).Append('+').Append((s.DrawMs / n).ToString("0.0"));
                s.UpdateMs = s.DrawMs = 0;
            }
            _stats = sb.ToString();
        }

        public void Dispose()
        {
            ReleaseScene();
            foreach (LayerSlot s in _slots) s.Layer.Dispose();
            _slots.Clear(); _drawOrder.Clear();
            _billboards.Dispose();
            _maps.Dispose();
            _depthView?.Dispose();
            _depthTexture?.Dispose();
            _gpu.Dispose();
        }
    }
}
