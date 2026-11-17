using System;
using System.Collections.Generic;
using System.Diagnostics;
using SharpDX.Direct3D11;
using MapyCzWpClientRT.Terrain3D.Gpu;

namespace MapyCzWpClientRT.Terrain3D.Layers
{
    /// <summary>One resident map tile on the GPU: the web-Mercator tile (Z, X, Y) it holds.</summary>
    internal sealed class MapTexEntry
    {
        public Texture2D Texture;
        public ShaderResourceView View;
        public int LastUsedFrame;
        public int Z, X, Y;
    }

    /// <summary>
    /// The draped map's textures: which map tile each part of the terrain wears, uploading finished tiles, and trimming
    /// the set to the memory budget. Decoupled from the mesh level of detail:
    ///
    /// A texture tile is chosen by on-screen texel density only. A mesh node is split into 16 blocks (4x4 of 8x8
    /// cells); each block uses the finest RESIDENT tile that covers it, looking up to the ancestors and at most two
    /// zoom levels finer than the node. A tile that is already good enough is never replaced and nothing coarser is
    /// requested again, so the mesh level changing never changes the map; only a clearly blurrier tile asks for a
    /// sharper one, after the coarse underlay.
    ///
    /// The text layer listens to <see cref="TileAdded"/> / <see cref="TileRemoved"/>: a map tile arrives with the
    /// label candidates found while it was rendered.
    /// </summary>
    internal sealed class MapTextureManager : IDisposable
    {
        /// <summary>Map texel density (texels per screen pixel) below which the next coarser level is used, from the style (<see cref="MapyCzWpClientRT.Core.MapStyleInfo.TexelTarget"/>).
        /// The old 2D map shows its tiles 1:1 (one tile pixel = one screen pixel) so its text and lines have their nominal size; the level whose density
        /// falls in [0.71, 1.41) - centred on 1.0 in log scale - gives the 3D view the same look (the tourist style). The winter style keeps the finer level longer.</summary>
        public double TexelTarget { get; private set; } = 0.71;

        private readonly GpuContext _gpu;
        private readonly Dictionary<long, MapTexEntry> _tex = new Dictionary<long, MapTexEntry>();
        private MapTileStreamer _streamer;
        private TerrainMemoryBudget _budget;
        private int _frame;

        /// <summary>Soft limits, set from the memory budget.</summary>
        /// <summary>The coarse level drawn first for a view of fine tiles (TileLoadingSettings.CoarseFirst).</summary>
        private const int CoarseZoom = 13;

        public int MaxTextures = 110;
        public int MaxNodes = 480;

        /// <summary>The result of <see cref="Resolve"/>: the entry of each of the node's 16 blocks (null = colour ramp) and of its skirts.</summary>
        public readonly MapTexEntry[] Blocks = new MapTexEntry[16];
        public MapTexEntry Skirt;

        /// <summary>Textures uploaded by the last <see cref="UploadReady"/>.</summary>
        public int UploadedLastFrame { get; private set; }

        public event Action<MapTileStreamer.Ready> TileAdded;
        public event Action<long> TileRemoved;

        public MapTextureManager(GpuContext gpu) { _gpu = gpu; }

        public bool Active { get { return _streamer != null; } }
        public int TileSize { get { return _streamer != null ? _streamer.TileSize : 384; } }
        public int ResidentCount { get { return _tex.Count; } }
        public bool Idle { get { return _streamer == null || _streamer.Idle; } }
        public TerrainMemoryBudget Budget { get { return _budget; } }

        public string Describe()
        {
            return _streamer == null ? "" : "map " + _tex.Count + " tex, " + _streamer.Queued + " queued, " + _streamer.Delivered + " done, " + _streamer.Failed + " failed";
        }

        /// <summary>A scene with a quadtree was set: start streaming map tiles for it.</summary>
        public void Start(HeightField field)
        {
            _streamer = new MapTileStreamer(field);
            TexelTarget = MapyCzWpClientRT.Core.MapStyleSettings.Current.TexelTarget;
            _budget = new TerrainMemoryBudget(_streamer.TileSize, TerrainQuadtree.Cells, Terrain3DLog.Write);
            MaxTextures = _budget.Textures; MaxNodes = _budget.Nodes;
        }

        /// <summary>The style changed: drop every texture and start a new stream with whatever style is selected now.</summary>
        public void Restart(HeightField field)
        {
            if (_streamer != null) _streamer.Cancel();
            DisposeTextures();
            _streamer = new MapTileStreamer(field);
            TexelTarget = MapyCzWpClientRT.Core.MapStyleSettings.Current.TexelTarget;
        }

        public void Stop()
        {
            if (_streamer != null) { _streamer.Cancel(); _streamer = null; }
            DisposeTextures();
            _budget = null;
        }

        private void DisposeTextures()
        {
            foreach (var e in _tex.Values) { e.View.Dispose(); e.Texture.Dispose(); }
            _tex.Clear();
            for (int i = 0; i < Blocks.Length; i++) Blocks[i] = null;
            Skirt = null;
        }

        /// <summary>The keys of textures drawn recently (their label candidates take part in the placement).</summary>
        public void CollectInUse(HashSet<long> keys, int maxAgeFrames)
        {
            foreach (var kv in _tex) if (_frame - kv.Value.LastUsedFrame < maxAgeFrames) keys.Add(kv.Key);
        }

        /// <summary>Picks the map tile of each of a node's 16 blocks and its skirts into <see cref="Blocks"/> / <see cref="Skirt"/>,
        /// and asks the streamer for better ones. <paramref name="gateOpen"/>: the terrain has settled, so the map may start loading.</summary>
        public void Resolve(QNode n, FrameInfo f, bool gateOpen)
        {
            int Z = n.Z;
            int minZ = MapTileStreamer.MinZoom;
            int zFine = Math.Min(Z + 2, MapTileStreamer.MaxZoom);
            double nodeDistance = f.NodeDistance(n);
            // Far ground gets no sharper map than its distance deserves (same caps as the mesh).
            if (!f.Ortho) zFine = Math.Max(minZ, Math.Min(zFine, TerrainQuadtree.DistanceZoomCap(nodeDistance)));

            // The level is chosen by texel density alone, for the 2D map's look: one tile pixel per screen pixel
            // (between 0.71 and 1.41 texels per pixel). A finer tile that happens to be resident from an earlier,
            // closer view is NOT used when the right one is - it would shrink every line and letter.
            int zIdeal = zFine;
            double prio = 0;
            if (gateOpen)
            {
                double ppm = f.Ortho ? f.OrthoPxPerMeter : f.FocalPx / Math.Max(nodeDistance, FrameInfo.NearPlane);
                double d0 = (_streamer.TileSize / Math.Max(1.0, n.MaxX - n.MinX)) / Math.Max(1e-6, ppm);   // texels/pixel at zoom Z
                zIdeal = Math.Max(minZ, Math.Min(zFine, Z + (int)Math.Ceiling(Math.Log(TexelTarget / d0, 2))));
                double dx = Math.Max(Math.Max(n.MinX - f.Camera.TargetX, 0.0), f.Camera.TargetX - n.MaxX);
                double dz = Math.Max(Math.Max(n.MinZ - f.Camera.TargetZ, 0.0), f.Camera.TargetZ - n.MaxZ);
                prio = Math.Sqrt(dx * dx + dz * dz);
            }

            long lastReq = -1, lastCoarse = -1;
            bool coarseFirst = gateOpen && zIdeal >= CoarseZoom + 2 && MapyCzWpClientRT.Core.TileLoadingSettings.CoarseFirst;
            for (int b = 0; b < 16; b++)
            {
                int q = b >> 2, s = b & 3;
                int fx = n.X * 4 + (((q & 1) << 1) | (s & 1));
                int fy = n.Y * 4 + (((q >> 1) << 1) | (s >> 1));        // block coordinates at zoom Z+2
                MapTexEntry e = null;
                // Preference: the ideal level, then finer ones, then coarser ones.
                for (int step = 0; step <= zFine - minZ + 1 && e == null; step++)
                {
                    int zz;
                    if (step == 0) zz = zIdeal;
                    else if (zIdeal + step <= zFine) zz = zIdeal + step;
                    else zz = zIdeal - (step - (zFine - zIdeal));
                    if (zz < minZ || zz > zFine) continue;
                    int d = Z + 2 - zz;
                    if (_tex.TryGetValue(MapTileStreamer.Key(zz, fx >> d, fy >> d), out e)) { e.LastUsedFrame = _frame; break; }
                    e = null;
                }
                Blocks[b] = e;

                if (gateOpen && (e == null || e.Z < zIdeal))
                {
                    int d2 = Z + 2 - zIdeal;
                    int tx = fx >> d2, ty = fy >> d2;
                    long k = MapTileStreamer.Key(zIdeal, tx, ty);
                    if (k != lastReq)
                    {
                        lastReq = k;
                        _streamer.Request(zIdeal, tx, ty, prio);
                    }
                    if (e == null)
                    {
                        int d3 = Z - minZ;
                        _streamer.Request(minZ, n.X >> d3, n.Y >> d3, prio - 1e5);      // coarse underlay first
                    }
                    // Nothing at least as sharp as zoom 13 here yet: that tile first (it covers 4x4 zoom-15 tiles), after the underlay, before the
                    // fine tiles - the view is filled after one render instead of after all of them.
                    if (coarseFirst && (e == null || e.Z < CoarseZoom))
                    {
                        int dc = Z + 2 - CoarseZoom;
                        long kc = MapTileStreamer.Key(CoarseZoom, fx >> dc, fy >> dc);
                        if (kc != lastCoarse)
                        {
                            lastCoarse = kc;
                            _streamer.Request(CoarseZoom, fx >> dc, fy >> dc, prio - 5e4);
                        }
                    }
                }
            }

            // Skirts hang off all four edges: they take the node-level tile (or an ancestor's).
            Skirt = null;
            for (int z = Math.Min(Z, MapTileStreamer.MaxZoom); z >= minZ; z--)
            {
                int d = Z - z;
                MapTexEntry e;
                if (_tex.TryGetValue(MapTileStreamer.Key(z, n.X >> d, n.Y >> d), out e)) { e.LastUsedFrame = _frame; Skirt = e; break; }
            }
            if (Skirt == null) Skirt = Blocks[0];
        }

        /// <summary>Asks for the map tile of a node the mesh prefetch settled on (outside the view, or near it), so it is there before the camera is. It
        /// asks for the node's own zoom (at least 12; the coarse underlay too), after everything on screen, and keeps a tile that is already here from being
        /// trimmed. Skipped while the picture is still settling or the texture budget is nearly used - the visible map comes first.</summary>
        public void Prefetch(QNode n, bool gateOpen, double priority)
        {
            if (!gateOpen || _streamer == null || n.Z < 12) return;
            int z = Math.Min(n.Z, MapTileStreamer.MaxZoom);
            int d = n.Z - z;
            int x = n.X >> d, y = n.Y >> d;
            MapTexEntry e;
            if (_tex.TryGetValue(MapTileStreamer.Key(z, x, y), out e)) { e.LastUsedFrame = _frame; return; }
            if (_tex.Count >= MaxTextures - 12) return;
            double prio = priority;
            _streamer.Request(z, x, y, prio);
            int underlay = n.Z - MapTileStreamer.MinZoom;
            if (underlay >= 0) _streamer.Request(MapTileStreamer.MinZoom, n.X >> underlay, n.Y >> underlay, prio - 1e5);
        }

        /// <summary>Uploads finished map tiles (a few per frame, time-boxed) and trims the cache to the budget.</summary>
        public void UploadReady(FrameInfo f, int nodesHeld)
        {
            UploadedLastFrame = 0;
            if (_streamer != null)
            {
                _streamer.SetView(f.Camera.TargetX, f.Camera.TargetZ, Math.Max(500.0, f.Camera.Distance));
            }
            if (_streamer == null) return;
            _frame++;
            if (_budget != null && _budget.Update(f.NowMs, _tex.Count, nodesHeld)) { MaxTextures = _budget.Textures; MaxNodes = _budget.Nodes; }

            var clock = Stopwatch.StartNew();
            int count = 0;
            MapTileStreamer.Ready r;
            int maxTex = f.Throttled ? 12 : 3, texMs = f.Throttled ? 40 : 5;
            while (count < maxTex && (count < 1 || clock.ElapsedMilliseconds < texMs) && _streamer.TryDequeueReady(out r))
            {
                if (_tex.ContainsKey(r.Key) || r.Texture == null) continue;
                try
                {
                    Texture2D texture = _gpu.CreateMippedTexture(r.Texture);
                    var handler = TileAdded;
                    if (handler != null) handler(r);
                    _tex[r.Key] = new MapTexEntry
                    {
                        Texture = texture,
                        View = new ShaderResourceView(_gpu.Device, texture),
                        LastUsedFrame = _frame,
                        Z = (int)(r.Key >> 48),
                        X = (int)((r.Key >> 24) & 0xFFFFFF),
                        Y = (int)(r.Key & 0xFFFFFF),
                    };
                    count++;
                    UploadedLastFrame++;
                }
                catch (Exception ex)
                {
                    Terrain3DLog.Write("map texture upload EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                }
            }

            if (_tex.Count > MaxTextures)
            {
                // Soft limit: only textures unused for ~2 s go. Far over it (a hard cap), anything not
                // drawn in the last few frames may go - the textures in use this frame are never touched.
                int age = _tex.Count > MaxTextures + Math.Max(15, MaxTextures / 4) ? 5 : 60;
                var old = new List<KeyValuePair<long, MapTexEntry>>();
                foreach (var kv in _tex)
                    if (_frame - kv.Value.LastUsedFrame > age) old.Add(kv);
                old.Sort((a, b) => a.Value.LastUsedFrame.CompareTo(b.Value.LastUsedFrame));
                int evict = Math.Min(old.Count, _tex.Count - (MaxTextures - Math.Max(5, MaxTextures / 10)));
                for (int i = 0; i < evict; i++)
                {
                    old[i].Value.View.Dispose();
                    old[i].Value.Texture.Dispose();
                    _tex.Remove(old[i].Key);
                    var handler = TileRemoved;
                    if (handler != null) handler(old[i].Key);
                    _streamer.Forget(old[i].Key);
                }
            }
        }

        public void Dispose() { Stop(); }
    }
}
