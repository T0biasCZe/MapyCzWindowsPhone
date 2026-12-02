using System;
using System.Collections.Generic;
using System.Diagnostics;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using MapyCzWpClientRT.Terrain3D.Gpu;
using MapFlags = SharpDX.Direct3D11.MapFlags;

namespace MapyCzWpClientRT.Terrain3D.Layers
{
    /// <summary>
    /// The ground: the streaming quadtree of height meshes, drawn with the draped map where a tile has arrived and with
    /// the altitude colour ramp elsewhere. Update selects the nodes for the view, uploads finished meshes, trims the GPU
    /// set to the memory budget and uploads map textures; Draw binds and draws them. The map tile of each part of a node
    /// is chosen by <see cref="MapTextureManager"/>.
    /// </summary>
    internal sealed class TerrainLayer : RenderLayerBase
    {
        private const int OrthoMeshZoomCap = 16;

        private sealed class ChunkBuffers
        {
            public SharpDX.Direct3D11.Buffer Vertices, Indices;
            public int IndexCount;
            public int[] RangeStart;                // see TerrainChunk.RangeStart
            public int[] BlockStart;                // see TerrainChunk.BlockStart
            // Raw (unexaggerated, uncurved) bounds of every vertex incl. skirts, for frustum culling.
            public float MinX, MaxX, MinY, MaxY, MinZ, MaxZ;
        }

        private readonly GpuContext _gpu;
        private readonly MapTextureManager _maps;
        private readonly VertexShader _vs;
        private readonly PixelShader _rampPs, _mapPs;
        private readonly InputLayout _layout;
        private readonly SharpDX.Direct3D11.Buffer _uvXformBuffer;

        private TerrainQuadtree _tree;
        private readonly List<QNode> _drawNodes = new List<QNode>();
        private readonly List<int> _drawMasks = new List<int>();
        private int _gpuNodeCount;
        private Func<QNode, bool> _visFn, _nearFn;
        private Func<QNode, int> _ringZoomCap;
        private Action<QNode> _ringHook;
        private Func<QNode, double> _ringPriority;

        /// <summary>Where the navigation route comes from; set by the renderer.</summary>
        public OverlayModel Model;

        // ---- the prefetch zone ----
        // Out of view, what is kept loaded depends on whether a route is being navigated:
        //  - with a route: a corridor along the part of it still ahead (to RouteAheadMeters), the finest (zoom 16) within 200 m of the line and coarser
        //    with the distance from it, down to zoom 12; loaded in the order along the route, the stretch nearest the current position first;
        //  - always: a ring around the point the camera follows (the whole 4 km without a route, 1.5 km with one), coarse with distance.
        // The camera may look the other way (back at the vehicle), so none of this depends on the view.
        private const double PrefetchRingMeters = 4000.0, PrefetchRingWithRouteMeters = 1500.0;
        private const double RouteAheadMeters = 6000.0, RouteSampleMeters = 150.0, RouteZoneMeters = 3500.0;
        private const string RouteSet = "route";

        private double[] _routeX = new double[64], _routeZ = new double[64], _routeS = new double[64];
        private int _routeCount, _routeVersion = -1;
        private double _routeBuiltMs, _routeTargetX, _routeTargetZ;

        /// <summary>The route still ahead, sampled every <see cref="RouteSampleMeters"/> from the point nearest the target (rebuilt when the route changes or the target moved on).</summary>
        private void UpdateRouteAhead(FrameInfo f)
        {
            if (Model == null) { _routeCount = 0; return; }
            double tx = f.Camera.TargetX, tz = f.Camera.TargetZ;
            if (Model.LineVersion == _routeVersion && f.NowMs - _routeBuiltMs < 700.0 && Math.Abs(tx - _routeTargetX) + Math.Abs(tz - _routeTargetZ) < 60.0) return;
            _routeVersion = Model.LineVersion; _routeBuiltMs = f.NowMs; _routeTargetX = tx; _routeTargetZ = tz;
            _routeCount = 0;

            var px = new List<double>(); var pz = new List<double>();
            foreach (KeyValuePair<string, List<MapLine>> set in Model.LineSets)
            {
                if (set.Key != RouteSet) continue;
                foreach (MapLine line in set.Value)
                {
                    if (!line.Placed || line.LocalX == null) continue;
                    for (int i = 0; i < line.LocalX.Length; i++) { px.Add(line.LocalX[i]); pz.Add(line.LocalZ[i]); }
                }
            }
            if (px.Count < 2) return;

            int nearest = 0; double best = double.MaxValue;
            for (int i = 0; i < px.Count; i++)
            {
                double dx = px[i] - tx, dz = pz[i] - tz, d2 = dx * dx + dz * dz;
                if (d2 < best) { best = d2; nearest = i; }
            }

            AddRouteSample(px[nearest], pz[nearest], 0.0);
            double along = 0.0, sinceSample = 0.0;
            for (int i = nearest + 1; i < px.Count && along < RouteAheadMeters; i++)
            {
                double dx = px[i] - px[i - 1], dz = pz[i] - pz[i - 1];
                double len = Math.Sqrt(dx * dx + dz * dz);
                if (len > 2000.0) continue;         // a jump between two separately drawn pieces, not a stretch of road
                along += len; sinceSample += len;
                if (sinceSample >= RouteSampleMeters) { AddRouteSample(px[i], pz[i], along); sinceSample = 0.0; }
            }
        }

        private void AddRouteSample(double x, double z, double along)
        {
            if (_routeCount == _routeX.Length)
            {
                Array.Resize(ref _routeX, _routeCount * 2); Array.Resize(ref _routeZ, _routeCount * 2); Array.Resize(ref _routeS, _routeCount * 2);
            }
            _routeX[_routeCount] = x; _routeZ[_routeCount] = z; _routeS[_routeCount] = along; _routeCount++;
        }

        private bool HasRoute { get { return _routeCount > 1; } }

        /// <summary>Distance from the node's footprint to the route ahead, and how far along the route the nearest part is.</summary>
        private double DistanceToRoute(QNode n, out double along)
        {
            double best = double.MaxValue; along = 0.0;
            for (int k = 0; k < _routeCount; k++)
            {
                double dx = Math.Max(Math.Max(n.MinX - _routeX[k], 0.0), _routeX[k] - n.MaxX);
                double dz = Math.Max(Math.Max(n.MinZ - _routeZ[k], 0.0), _routeZ[k] - n.MaxZ);
                double d2 = dx * dx + dz * dz;
                if (d2 < best) { best = d2; along = _routeS[k]; }
            }
            return Math.Sqrt(best);
        }

        private bool IsPrefetchNear(QNode n)
        {
            if (_frame.IsNodeVisible(n, 0.4f)) return true;
            if (DistanceToTarget(n) < (HasRoute ? PrefetchRingWithRouteMeters : PrefetchRingMeters)) return true;
            double along;
            return HasRoute && DistanceToRoute(n, out along) < RouteZoneMeters;
        }

        private int PrefetchZoomFor(QNode n)
        {
            if (_frame.IsNodeVisible(n, 0.4f)) return int.MaxValue;
            double dt = DistanceToTarget(n);
            int zoom = dt < (HasRoute ? PrefetchRingWithRouteMeters : PrefetchRingMeters) ? RingZoom(dt) : 0;
            if (HasRoute)
            {
                double along;
                double dr = DistanceToRoute(n, out along);
                if (dr < RouteZoneMeters) zoom = Math.Max(zoom, RouteZoom(dr));
            }
            return zoom;
        }

        /// <summary>Metres of route ahead that load on the same footing as what is on screen (the priority of a visible node is its distance from the target in
        /// metres, so a stretch 1 km down the road goes before a hill 8 km away); further ahead it waits for everything visible.</summary>
        private const double RouteUrgentMeters = 2500.0;

        /// <summary>How much a metre along the route weighs against a metre of plain distance (2 = half the urgency).</summary>
        private const double RoutePriorityFactor = 2.0;

        /// <summary>The loading priority of a prefetched node: along the route for what lies near it (the nearest stretch first, the verges after the road),
        /// otherwise after all that is visible, by distance from the target.</summary>
        private double PrefetchMetric(QNode n)
        {
            if (HasRoute)
            {
                double along;
                double dr = DistanceToRoute(n, out along);
                if (dr < RouteZoneMeters)
                {
                    // Counted double: a prefetched stretch N metres down the road waits behind a tile on screen that is N metres away and not loaded yet.
                    double ahead = (along + dr * 2.0) * RoutePriorityFactor;
                    return ahead < RouteUrgentMeters * RoutePriorityFactor ? ahead : 1e5 + ahead;
                }
            }
            return 1e5 + DistanceToTarget(n) + (HasRoute ? RouteAheadMeters : 0.0);
        }

        /// <summary>Zoom of the corridor by distance from the route line: 16 within 200 m, down to 12 at the edge.</summary>
        private static int RouteZoom(double metersFromRoute)
        {
            if (metersFromRoute < 200) return 16;
            if (metersFromRoute < 600) return 15;
            if (metersFromRoute < 1200) return 14;
            if (metersFromRoute < 2200) return 13;
            return 12;
        }

        private double DistanceToTarget(QNode n)
        {
            double tx = _frame.Camera.TargetX, tz = _frame.Camera.TargetZ;
            double dx = Math.Max(Math.Max(n.MinX - tx, 0.0), tx - n.MaxX);
            double dz = Math.Max(Math.Max(n.MinZ - tz, 0.0), tz - n.MaxZ);
            return Math.Sqrt(dx * dx + dz * dz);
        }

        /// <summary>How detailed the out-of-view ring is at a distance from the target: fine right under it, down to zoom 12 at the far edge.</summary>
        private static int RingZoom(double meters)
        {
            if (meters < 300) return 16;
            if (meters < 800) return 15;
            if (meters < 1600) return 14;
            if (meters < 2600) return 13;
            return 12;
        }
        private Func<QNode, double> _cellFn, _distFn;
        private FrameInfo _frame;

        // per-frame state shared between Update and Draw
        private int _uploadedMeshes;
        private double _msUpload, _msSelect, _msMap;
        private MapTexEntry _boundEntry;
        private QNode _boundNode;
        private bool _mapPsOn;

        // the map waits until the terrain has settled
        private bool _mapGateOpen;
        private double _gateTau, _gateChangedMs;
        private int _quietFrames;
        private bool _busy;

        // idle throttling and the detail governor's frame-cost input
        private bool _throttled;
        private int _resumeLogFrames;
        private double _measuredFrameMs, _accMeasCpu, _accMeasGpu;
        private int _measCount;
        private double _lastSelectMs;

        // stats
        private int _statFrames;
        private double _accUpload, _accSelect, _accMap, _accDraw, _maxCpu;
        private string _stats = "";

        /// <summary>Draw the draped map where a node has one; off = altitude colour ramp only.</summary>
        public bool DrapeEnabled = true;
        public int TriangleCount { get; private set; }
        /// <summary>Latched: the first complete load (terrain + map tiles) has finished. Until then the page must not throttle.</summary>
        public bool FirstLoadDone { get; private set; }

        public TerrainLayer(GpuContext gpu, MapTextureManager maps)
        {
            _gpu = gpu;
            _maps = maps;
            _vs = gpu.CreateVertexShader(TerrainHlsl.Source, "VSTerrain", new[]
            {
                new InputElement("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new InputElement("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
                new InputElement("TEXCOORD", 0, Format.R32_Float, 24, 0),
                new InputElement("TEXCOORD", 1, Format.R32G32_Float, 28, 0),
            }, out _layout);
            _rampPs = gpu.CreatePixelShader(TerrainHlsl.Source, "PSTerrain");
            _mapPs = gpu.CreatePixelShader(TerrainHlsl.Source, "PSTerrainMap");
            _uvXformBuffer = new SharpDX.Direct3D11.Buffer(gpu.Device, 16,
                ResourceUsage.Dynamic, BindFlags.ConstantBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);
        }

        public override string Name { get { return "terrain"; } }
        public override LayerPass Pass { get { return LayerPass.Terrain; } }
        public override bool Busy { get { return _busy; } }

        // ---- scene ----

        public override void SetScene(SceneInfo scene)
        {
            _tree = scene.Tree;
            if (_tree != null) _tree.ResetGpu();
            _gpuNodeCount = 0;
        }

        public override void ReleaseScene()
        {
            if (_tree != null)
            {
                foreach (QNode n in _tree.AllNodes)
                {
                    var cb = n.Gpu as ChunkBuffers;
                    if (cb != null) { cb.Vertices.Dispose(); cb.Indices.Dispose(); }
                }
                _tree.ResetGpu();
            }
            _tree = null;
            _drawNodes.Clear();
            _gpuNodeCount = 0;
            _mapGateOpen = false; _gateChangedMs = 0; _gateTau = 0; _quietFrames = 0; FirstLoadDone = false;
            _boundEntry = null; _boundNode = null;
            TriangleCount = 0;
        }

        public override void OnMapReloaded()
        {
            _boundEntry = null; _boundNode = null;
        }

        // ---- idle throttling ----

        /// <summary>Set while the page redraws from its slow idle timer. On either switch the last frame time is forgotten:
        /// the first gap across the switch (up to 500 ms) is the timer's, not a frame's cost.</summary>
        public void SetThrottled(bool throttled)
        {
            if (throttled == _throttled) return;
            if (!throttled) _resumeLogFrames = 20;
            _throttled = throttled; _measuredFrameMs = 0; _lastSelectMs = 0;
        }

        /// <summary>One idle frame's cost: CPU until the commands were flushed, then GPU until done. Negative = measuring
        /// failed (the governor then holds).</summary>
        public void ReportMeasuredFrame(double cpuMs, double gpuMs)
        {
            if (cpuMs < 0) { _measuredFrameMs = 0; return; }
            _measuredFrameMs = Math.Max(cpuMs, gpuMs);      // CPU and GPU overlap at full rate: the larger one is the closer estimate
            _accMeasCpu += cpuMs; _accMeasGpu += gpuMs; _measCount++;
            if (_measCount >= 10)
            {
                Terrain3DLog.Write("idle frame cost (avg of 10): cpu " + (_accMeasCpu / _measCount).ToString("0.0") +
                                   " ms + gpu " + (_accMeasGpu / _measCount).ToString("0.0") + " ms, tau " +
                                   (_tree != null ? _tree.TauCellPixels.ToString("0.0") : "-"));
                _accMeasCpu = _accMeasGpu = 0; _measCount = 0;
            }
        }

        // ---- per frame: select, upload, trim ----

        public override void Update(FrameInfo f)
        {
            _frame = f;
            if (_tree == null) return;
            if (_visFn == null)
            {
                _visFn = n => _frame.IsNodeVisible(n);
                // The prefetch zone: the view widened by 40% of the screen on every side, plus a ring around the point the camera follows. The ring
                // is what keeps a vehicle's way loaded when the camera looks the other way (back at it): the ground ahead of it is then behind
                // the camera and outside any widened view.
                _nearFn = IsPrefetchNear;
                _ringZoomCap = PrefetchZoomFor;
                _ringPriority = PrefetchMetric;
                _cellFn = n => _frame.NodeCellPixels(n);
                _distFn = n => _frame.NodeDistance(n);
            }

            // Upload finished meshes: a few per frame so no frame stalls on a burst.
            int uploaded = 0;
            QNode up;
            var uploadClock = Stopwatch.StartNew();
            while (uploaded < 24 && (uploaded < 2 || uploadClock.ElapsedMilliseconds < (f.Throttled ? 30 : 6)) && _tree.TryDequeueUpload(out up))
            {
                TerrainChunk chunk = up.Cpu;
                if (chunk == null || up.Gpu != null) continue;
                var nb = new ChunkBuffers
                {
                    Vertices = _gpu.CreateImmutable(chunk.Vertices, BindFlags.VertexBuffer),
                    Indices = _gpu.CreateImmutable(chunk.Indices, BindFlags.IndexBuffer),
                    IndexCount = chunk.Indices.Length,
                    RangeStart = chunk.RangeStart,
                    BlockStart = chunk.BlockStart,
                };
                ComputeBounds(nb, chunk);
                up.Gpu = nb;
                up.Cpu = null;
                _gpuNodeCount++;
                uploaded++;
            }
            _uploadedMeshes = uploaded;

            double nowMs = f.NowMs;
            double frameMs = _lastSelectMs > 0 ? Math.Min(250.0, nowMs - _lastSelectMs) : 33.0;
            // Idle-throttled (5 / 2 fps from a timer): the gap between frames is deliberate, not cost.
            // Use the previous frame's MEASURED cost instead (CPU + GPU, see Terrain3DHost.MeasureFrame),
            // never below one vsync. 0 = not measured yet: the governor holds its speed-based decisions.
            if (_throttled) frameMs = _measuredFrameMs > 0 ? Math.Max(16.7, _measuredFrameMs) : 0;
            _tree.IdleThrottled = _throttled;
            // Straight down the relief is only shading: z16 cells (~12 m) are plenty and far cheaper than z20.
            _tree.MeshZoomCap = f.Ortho ? OrthoMeshZoomCap : TerrainQuadtree.MaxZoom;
            if (_resumeLogFrames > 0 && !_throttled)
            {
                Terrain3DLog.Write("resume frame " + (21 - _resumeLogFrames) + ": " + frameMs.ToString("0") + " ms, tau " + _tree.TauCellPixels.ToString("0.0"));
                _resumeLogFrames--;
            }
            _lastSelectMs = nowMs;
            _msUpload = uploadClock.Elapsed.TotalMilliseconds;
            long tSel = Stopwatch.GetTimestamp();
            UpdateRouteAhead(f);
            if (_ringHook == null) _ringHook = n => _maps.Prefetch(n, _mapGateOpen, PrefetchMetric(n));
            _tree.PrefetchPriority = _ringPriority;
            _tree.PrefetchZoomCap = _ringZoomCap;
            _tree.PrefetchHook = _ringHook;
            _tree.Select(f.Camera.TargetX, f.Camera.TargetZ, _visFn, _cellFn, _distFn, _drawNodes, _drawMasks, frameMs, _nearFn);
            _msSelect = (Stopwatch.GetTimestamp() - tSel) * 1000.0 / Stopwatch.Frequency;

            // The map waits until the terrain has settled: a complete first picture and a detail
            // threshold that has held steady (the governor is still swinging while it ramps in).
            // Time-based, not frame-based: at a throttled 3-5 fps "20 frames" is many seconds. Open when
            // tau has held 300 ms, or is already within 20% of its floor (the detail has all but arrived).
            double tau = _tree.TauCellPixels;
            if (Math.Abs(tau - _gateTau) > _gateTau * 0.02) { _gateTau = tau; _gateChangedMs = nowMs; }
            bool gateSteady = nowMs - _gateChangedMs >= 300.0 || tau <= TerrainQuadtree.BaseTauCellPixels * 1.2;
            if (!_mapGateOpen && _tree.PictureComplete && gateSteady)
            {
                _mapGateOpen = true;
                Terrain3DLog.Write("map gate open: first complete picture, tau steady at " + tau.ToString("0.0") + " px");
            }

            EvictNodes();
            long tMap = Stopwatch.GetTimestamp();
            _maps.UploadReady(f, _gpuNodeCount);
            _msMap = (Stopwatch.GetTimestamp() - tMap) * 1000.0 / Stopwatch.Frequency;

            // Anything still arriving or settling keeps the page at full frame rate (see the idle throttle).
            _busy = uploaded > 0 || _maps.UploadedLastFrame > 0 || _tree.QueuedCount > 0 || !_mapGateOpen ||
                    (_maps.Active && _mapGateOpen && !_maps.Idle);

            if (!FirstLoadDone && _mapGateOpen && _maps.Active && _maps.Idle && _tree.QueuedCount == 0 &&
                uploaded == 0 && _maps.UploadedLastFrame == 0)
            {
                if (++_quietFrames >= 3) { FirstLoadDone = true; Terrain3DLog.Write("first load complete (terrain + map tiles)"); }
            }
            else _quietFrames = 0;
        }

        /// <summary>Frees the GPU buffers of nodes that have not been drawn for a while once too many are resident. They
        /// are simply rebuilt from the cached terrain tile if needed again.</summary>
        private void EvictNodes()
        {
            int maxNodes = _maps.MaxNodes;
            if (_gpuNodeCount <= maxNodes) return;
            int frame = _tree.Frame;
            var candidates = new List<QNode>();
            foreach (QNode n in _tree.AllNodes)
                if (n.Gpu != null && frame - n.LastUsedFrame > 90) candidates.Add(n);
            candidates.Sort((a, b) => a.LastUsedFrame.CompareTo(b.LastUsedFrame));
            int evict = Math.Min(candidates.Count, _gpuNodeCount - (maxNodes - Math.Max(10, maxNodes / 20)));
            for (int i = 0; i < evict; i++)
            {
                var cb = candidates[i].Gpu as ChunkBuffers;
                if (cb != null) { cb.Vertices.Dispose(); cb.Indices.Dispose(); }
                _tree.Forget(candidates[i]);
                _gpuNodeCount--;
            }
        }

        private static void ComputeBounds(ChunkBuffers b, TerrainChunk c)
        {
            float x0 = float.MaxValue, y0 = float.MaxValue, z0 = float.MaxValue;
            float x1 = float.MinValue, y1 = float.MinValue, z1 = float.MinValue;
            float[] v = c.Vertices;
            int n = c.VertexCount > 0 ? c.VertexCount : v.Length / TerrainChunk.FloatsPerVertex;
            for (int i = 0; i < n; i++)
            {
                int o = i * TerrainChunk.FloatsPerVertex;
                float x = v[o], y = v[o + 1], z = v[o + 2];
                if (x < x0) x0 = x; if (x > x1) x1 = x;
                if (y < y0) y0 = y; if (y > y1) y1 = y;
                if (z < z0) z0 = z; if (z > z1) z1 = z;
            }
            b.MinX = x0; b.MaxX = x1; b.MinY = y0; b.MaxY = y1; b.MinZ = z0; b.MaxZ = z1;
        }

        // ---- draw ----

        public override void Draw(GpuContext gpu, FrameInfo f)
        {
            if (_tree == null) return;
            DeviceContext ctx = gpu.Context;
            ctx.OutputMerger.SetDepthStencilState(gpu.DepthWrite, 0);
            ctx.OutputMerger.SetBlendState(null);
            ctx.InputAssembler.InputLayout = _layout;
            ctx.VertexShader.Set(_vs);
            ctx.PixelShader.Set(_rampPs);
            ctx.PixelShader.SetSampler(0, gpu.Anisotropic);
            int stride = TerrainChunk.FloatsPerVertex * sizeof(float);
            int tris = 0, draws = 0;
            _boundEntry = null; _boundNode = null; _mapPsOn = false;
            bool useMap = DrapeEnabled && _maps.Active;
            long tDraw = Stopwatch.GetTimestamp();
            for (int di = 0; di < _drawNodes.Count; di++)
            {
                var cb = _drawNodes[di].Gpu as ChunkBuffers;
                if (cb == null) continue;
                int mask = _drawMasks[di];
                QNode node = _drawNodes[di];

                ctx.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(cb.Vertices, stride, 0));
                ctx.InputAssembler.SetIndexBuffer(cb.Indices, Format.R16_UInt, 0);

                if (useMap && node.Z >= MapTileStreamer.MinZoom && cb.BlockStart != null)
                {
                    _maps.Resolve(node, f, _mapGateOpen);
                    DrawTextured(ctx, cb, node, mask, ref tris, ref draws);
                    continue;
                }
                BindRamp(ctx);
                if (mask == 0xF)
                {
                    ctx.DrawIndexed(cb.IndexCount, 0, 0);
                    tris += cb.IndexCount / 3;
                    continue;
                }
                // Only some quarters: the others are drawn by finer nodes. Skirts go with it.
                for (int q = 0; q < 4; q++)
                {
                    if ((mask & (1 << q)) == 0) continue;
                    int start = cb.RangeStart[q], count = cb.RangeStart[q + 1] - start;
                    ctx.DrawIndexed(count, start, 0);
                    tris += count / 3;
                }
                int skirt = cb.RangeStart[5] - cb.RangeStart[4];
                ctx.DrawIndexed(skirt, cb.RangeStart[4], 0);
                tris += skirt / 3;
            }
            ctx.PixelShader.SetShaderResource(0, null);
            TriangleCount = tris;
            double msDraw = (Stopwatch.GetTimestamp() - tDraw) * 1000.0 / Stopwatch.Frequency;

            _accUpload += _msUpload; _accSelect += _msSelect; _accMap += _msMap; _accDraw += msDraw;
            double cpu = _msUpload + _msSelect + _msMap + msDraw;
            if (cpu > _maxCpu) _maxCpu = cpu;
            _statFrames++;
            if (_statFrames >= 30)
            {
                double n = _statFrames;
                _statFrames = 0;
                var budget = _maps.Budget;
                _stats = _tree.Describe() + ", " + _gpuNodeCount + " on GPU, " + tris + " tris, " + draws + " draws" +
                         (_maps.Active ? "; " + _maps.Describe() : "") +
                         "; cpu ms/frame: select " + (_accSelect / n).ToString("0.0") + ", mesh up " + (_accUpload / n).ToString("0.0") +
                         ", map up " + (_accMap / n).ToString("0.0") + ", draw " + (_accDraw / n).ToString("0.0") + " (worst " + _maxCpu.ToString("0") + ")" +
                         (budget != null ? "; memory: " + budget.Text : "") +
                         (f.Ortho ? OrthoZoomText(f) : "") +
                         "; builds base " + _tree.WantedBase + " visible " + _tree.WantedVisible + " stone " + _tree.WantedStone + " prefetch " + _tree.WantedPrefetch;
                _accUpload = _accSelect = _accMap = _accDraw = _maxCpu = 0;
            }
        }

        public override string Describe() { return _stats; }

        /// <summary>Top-down scale expressed as the old 2D map's zoom: metres per screen pixel, the fractional zoom whose
        /// tiles are shown 1:1 at that scale, and the tile zoom the texture choice picks for it.</summary>
        private string OrthoZoomText(FrameInfo f)
        {
            if (f.Scene == null || f.Scene.Field == null || f.OrthoPxPerMeter <= 0f) return "";
            double zoom2D = TerrainShading.OrthoDisplayZoom(f);
            double mpp = 1.0 / f.OrthoPxPerMeter;
            return "; top-down " + mpp.ToString("0.00") + " m/px = 2D zoom " + zoom2D.ToString("0.00") + " (texture z" +
                   (int)Math.Max(MapTileStreamer.MinZoom, Math.Min(MapTileStreamer.MaxZoom, Math.Ceiling(zoom2D + Math.Log(_maps.TexelTarget, 2)))) + ")";
        }

        private void BindRamp(DeviceContext ctx)
        {
            if (_mapPsOn) { ctx.PixelShader.Set(_rampPs); _mapPsOn = false; }
        }

        private void BindMap(DeviceContext ctx, MapTexEntry e, QNode n)
        {
            if (!(_boundEntry == e && _boundNode == n))
            {
                // node-uv -> tile-uv: scale 2^(z - Z), offset X*scale - tileX (all powers of two, exact).
                double s = e.Z >= n.Z ? (double)(1 << (e.Z - n.Z)) : 1.0 / (1 << (n.Z - e.Z));
                var xf = new Vector4((float)s, (float)s, (float)(n.X * s - e.X), (float)(n.Y * s - e.Y));
                DataStream xs;
                ctx.MapSubresource(_uvXformBuffer, MapMode.WriteDiscard, MapFlags.None, out xs);
                using (xs) xs.Write(xf);
                ctx.UnmapSubresource(_uvXformBuffer, 0);
                ctx.PixelShader.SetShaderResource(0, e.View);
                _boundEntry = e; _boundNode = n;
            }
            if (!_mapPsOn)
            {
                ctx.PixelShader.Set(_mapPs);
                ctx.PixelShader.SetConstantBuffer(1, _uvXformBuffer);
                _mapPsOn = true;
            }
        }

        private void DrawRange(DeviceContext ctx, MapTexEntry e, QNode n, int start, int end, ref int tris, ref int draws)
        {
            int count = end - start;
            if (count <= 0) return;
            if (e == null) BindRamp(ctx); else BindMap(ctx, e, n);
            ctx.DrawIndexed(count, start, 0);
            tris += count / 3;
            draws++;
        }

        private void DrawTextured(DeviceContext ctx, ChunkBuffers cb, QNode n, int mask, ref int tris, ref int draws)
        {
            MapTexEntry[] blk = _maps.Blocks;
            MapTexEntry skirt = _maps.Skirt;
            int[] bs = cb.BlockStart;
            if (mask == 0xF)
            {
                bool same = true;
                for (int b = 1; b < 16 && same; b++) same = blk[b] == blk[0];
                if (same && skirt == blk[0])
                {
                    DrawRange(ctx, blk[0], n, 0, cb.IndexCount, ref tris, ref draws);
                    return;
                }
            }
            for (int q = 0; q < 4; q++)
            {
                if ((mask & (1 << q)) == 0) continue;
                int b0 = q * 4;
                if (blk[b0] == blk[b0 + 1] && blk[b0] == blk[b0 + 2] && blk[b0] == blk[b0 + 3])
                {
                    DrawRange(ctx, blk[b0], n, bs[b0], b0 + 4 < 16 ? bs[b0 + 4] : bs[16], ref tris, ref draws);
                }
                else
                {
                    for (int b = b0; b < b0 + 4; b++)
                        DrawRange(ctx, blk[b], n, bs[b], b + 1 < 16 ? bs[b + 1] : bs[16], ref tris, ref draws);
                }
            }
            DrawRange(ctx, skirt, n, bs[16], cb.IndexCount, ref tris, ref draws);
        }

        public override void Dispose()
        {
            ReleaseScene();
            _uvXformBuffer.Dispose();
            _mapPs.Dispose();
            _rampPs.Dispose();
            _layout.Dispose();
            _vs.Dispose();
        }
    }
}
