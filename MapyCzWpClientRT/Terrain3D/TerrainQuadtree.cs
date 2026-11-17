using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using MapRender.Raster;
using MapyCzWpClientRT.Modules.Renderer;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>One decoded terrain-v1 tile: 516x516 altitudes in metres (512 + 2 px overlap each side).</summary>
    internal sealed class TerrainTileData
    {
        public const int Size = 516;
        public float[] Elev;            // null = failed
        public long LastUsedMs;
        public long RetryAtMs;          // failed tiles are retried after this
    }

    /// <summary>One node of the terrain quadtree: web-Mercator tile (Z, X, Y) with a 32x32-cell mesh.
    /// Everything except <see cref="Gpu"/> and the selection fields may be written by a worker thread.</summary>
    internal sealed class QNode
    {
        public readonly int Z, X, Y;
        public readonly QNode Parent;
        public QNode[] Children;                       // created lazily by the UI thread

        // Local-metre footprint (x east, z north) and the altitude range (parent's until the mesh exists).
        public double MinX, MaxX, MinZ, MaxZ;
        public volatile float MinY = -500f, MaxY = 9000f;

        public volatile TerrainChunk Cpu;              // built mesh waiting for upload
        public object Gpu;                             // renderer-owned buffers; UI thread only
        public volatile bool Requested;                // queued, building, or built
        public long FailedUntilMs;
        public double Priority;                        // smaller = sooner
        public int LastWantedFrame;
        public bool Refined;                           // refined last frame (selection hysteresis)
        public int LastUsedFrame;

        public QNode(int z, int x, int y, QNode parent) { Z = z; X = x; Y = y; Parent = parent; }
    }

    /// <summary>
    /// The streaming terrain: a quadtree of web-Mercator tiles, each a 32x32-cell mesh built from the
    /// terrain-v1 tile that covers it (tile zoom = node zoom - 4, clamped 7..16, so one tile feeds up
    /// to 256 nodes and each node's cells are exactly one sample apart at z12+).
    ///
    /// Selection (every frame, UI thread): start at the z8 tiles around the camera and refine a node
    /// while its cells would be wider than <see cref="TauCellPixels"/> on screen. A node is replaced by
    /// its four children only when every VISIBLE child has its mesh on the GPU, so there is never a
    /// hole: until then the parent keeps drawing. Meshes are built on two worker threads, nearest
    /// first; the renderer uploads a few per frame. Contains no SharpDX types.
    /// </summary>
    internal sealed class TerrainQuadtree : IHeightSource
    {
        public const int RootZoom = 8;
        public const int MaxZoom = 20;
        /// <summary>Finest mesh level worth building right now (the renderer lowers it for the top-down 2D view).</summary>
        public int MeshZoomCap = MaxZoom;
        public const int Cells = 32;
        public const double BaseTauCellPixels = 8.0;    // refine while a cell is wider than this on screen (was 16: detail arrived too late)
        private const int MaxCachedTiles = 40;
        // Mostly waiting on the network (a cold terrain tile is 0.5-3 s), so more workers than cores.
        private const int WorkerCount = 6;

        private readonly HeightField _frame;
        private readonly Dictionary<long, QNode> _nodes = new Dictionary<long, QNode>();
        private readonly ConcurrentDictionary<long, Lazy<TerrainTileData>> _tiles = new ConcurrentDictionary<long, Lazy<TerrainTileData>>();
        private readonly ConcurrentQueue<QNode> _uploads = new ConcurrentQueue<QNode>();
        private readonly List<QNode> _queue = new List<QNode>();
        private readonly object _queueLock = new object();
        private int _workers;
        private volatile int _zoomMask;
        private volatile int _frameNo;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly RTTileStore _store = new RTTileStore();
        private readonly RTImageDecoder _decoder = new RTImageDecoder();

        public double TauCellPixels = BaseTauCellPixels;
        public int DrawnCount, QueuedCount, TileCount, NodeCount, TriangleEstimate;
        public int Frame { get { return _frameNo; } }
        public HeightField Frame0 { get { return _frame; } }

        // Counters for the log.
        private int _meshesBuilt, _tilesLoaded, _tilesFailed;
        private long _meshMsTotal;

        public TerrainQuadtree(HeightField frame)
        {
            _frame = frame;
        }

        private static long Key(int z, int x, int y) { return ((long)z << 56) | ((long)x << 28) | (uint)y; }

        // ------------------------------------------------------------------ height lookup

        /// <summary>Altitude from the finest decoded terrain tile covering the point; falls back to the
        /// start block until a tile has arrived. Safe from any thread, never blocks.</summary>
        public float HeightAt(double x, double z)
        {
            int zoom;
            return HeightAtZoom(x, z, out zoom);
        }

        /// <summary>HeightAt, also reporting which tile zoom answered (0 = the start block). For camera diagnostics.</summary>
        public float HeightAtZoom(double x, double z, out int zoom)
        {
            zoom = 0;
            int mask = _zoomMask;
            for (int zt = 16; zt >= 7; zt--)
            {
                if ((mask & (1 << zt)) == 0) continue;
                double tx, ty;
                _frame.LocalToTile(zt, x, z, out tx, out ty);
                int ix = (int)Math.Floor(tx), iy = (int)Math.Floor(ty);
                Lazy<TerrainTileData> lazy;
                if (!_tiles.TryGetValue(Key(zt, ix, iy), out lazy) || !lazy.IsValueCreated) continue;
                TerrainTileData t = lazy.Value;
                if (t.Elev == null) continue;
                t.LastUsedMs = _nowMs;                       // keeps the tile under the camera from being evicted (time stamped once per frame)
                zoom = zt;
                return Bilinear(t.Elev, (tx - ix) * 512.0, (ty - iy) * 512.0);
            }
            return _frame.HeightAt(x, z);
        }

        private static float Bilinear(float[] e, double sx, double sy)
        {
            double u = sx + 2, v = sy + 2;
            if (u < 0) u = 0; else if (u > TerrainTileData.Size - 1.001) u = TerrainTileData.Size - 1.001;
            if (v < 0) v = 0; else if (v > TerrainTileData.Size - 1.001) v = TerrainTileData.Size - 1.001;
            int x0 = (int)u, y0 = (int)v;
            float fx = (float)(u - x0), fy = (float)(v - y0);
            int i = y0 * TerrainTileData.Size + x0;
            float a = e[i], b = e[i + 1], c = e[i + TerrainTileData.Size], d = e[i + TerrainTileData.Size + 1];
            float top = a + (b - a) * fx, bot = c + (d - c) * fx;
            return top + (bot - top) * fy;
        }

        // ------------------------------------------------------------------ nodes

        private QNode GetNode(int z, int x, int y, QNode parent)
        {
            long key = Key(z, x, y);
            QNode n;
            if (_nodes.TryGetValue(key, out n)) return n;
            n = new QNode(z, x, y, parent);
            double x0, z0, x1, z1;
            _frame.TileToLocal(z, x, y, out x0, out z0);
            _frame.TileToLocal(z, x + 1, y + 1, out x1, out z1);
            n.MinX = Math.Min(x0, x1); n.MaxX = Math.Max(x0, x1);
            n.MinZ = Math.Min(z0, z1); n.MaxZ = Math.Max(z0, z1);
            if (parent != null) { n.MinY = parent.MinY; n.MaxY = parent.MaxY; }
            _nodes[key] = n;
            return n;
        }

        public IEnumerable<QNode> AllNodes { get { return _nodes.Values; } }

        /// <summary>Forget every GPU handle (device re-created). CPU tiles stay cached, so rebuilding is quick.</summary>
        public void ResetGpu()
        {
            foreach (QNode n in _nodes.Values)
            {
                n.Gpu = null;
                n.Cpu = null;
                n.Requested = false;
            }
            QNode drop;
            while (_uploads.TryDequeue(out drop)) { }
            lock (_queueLock) _queue.Clear();
        }

        /// <summary>Called by the renderer for nodes it evicted.</summary>
        public void Forget(QNode n)
        {
            n.Gpu = null;
            n.Cpu = null;
            n.Requested = false;
        }

        public bool TryDequeueUpload(out QNode node) { return _uploads.TryDequeue(out node); }

        // ------------------------------------------------------------------ selection

        /// <summary>Clock read once per frame (Select), for height lookups that stamp tiles as used.</summary>
        private volatile int _nowMs;

        /// <summary>Fills <paramref name="draw"/> with the nodes to draw this frame.</summary>
        /// <param name="isVisible">frustum test for a node's box</param>
        /// <param name="cellPixels">on-screen width in pixels of one cell of the node</param>
        public void Select(double camX, double camZ, Func<QNode, bool> isVisible, Func<QNode, double> cellPixels,
                           Func<QNode, double> distance, List<QNode> draw, List<int> masks, double frameMs,
                           Func<QNode, bool> isNearVisible = null)
        {
            _nowMs = (int)_clock.ElapsedMilliseconds;
            _isNear = isNearVisible;
            _dist = distance;
            _frameNo++;
            draw.Clear();
            masks.Clear();
            _targetX = camX;
            _targetZ = camZ;
            _demand = 0;
            _leafMisses = 0;
            _prefetchBudget = 48;

            double tx, ty;
            _frame.LocalToTile(RootZoom, camX, camZ, out tx, out ty);
            int cx = (int)Math.Floor(tx), cy = (int)Math.Floor(ty);
            int max = (1 << RootZoom) - 1;
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int x = cx + dx, y = cy + dy;
                    if (x < 0 || y < 0 || x > max || y > max) continue;
                    QNode root = GetNode(RootZoom, x, y, null);
                    Visit(root, isVisible, cellPixels, distance, draw, masks);
                }
            }

            DrawnCount = draw.Count;
            NodeCount = _nodes.Count;
            TileCount = _tiles.Count;
            TriangleEstimate = draw.Count * (2048 + 256);
            lock (_queueLock) QueuedCount = _queue.Count;

            // Detail governor. Target: >= 15 fps (frame <= ~66 ms), never below ~10 fps. A frame time
            // over ~75 ms or too many nodes -> coarser cells; comfortably fast and few nodes -> finer,
            // down to the base. Smoothed frame time so one hitch does not swing it.
            if (frameMs <= 0)
            {
                // Frame cost unknown (page idle-throttled): only the demand limit may act, and it only
                // ever coarsens. The speed-based state is kept as it was for when full rate resumes.
                Demand = _demand;
                if (!_stonesEnabled && _leafMisses == 0 && _demand > 0 && draw.Count > 0) _stonesEnabled = true;
                if (_demand > 260)
                    TauCellPixels = Math.Min(64.0, TauCellPixels * (_demand > 500 ? 1.15 : 1.05));
                return;
            }
            if (IdleThrottled)
            {
                // Idle frames are measured one at a time and read high (clocks are down): they may justify
                // MORE detail when even that pessimistic number is low, never less. The smoothed full-rate
                // average is left alone, so resuming starts from the detail level the user last had.
                Demand = _demand;
                if (!_stonesEnabled && _leafMisses == 0 && _demand > 0 && draw.Count > 0) _stonesEnabled = true;
                if (_demand > 260) TauCellPixels = Math.Min(64.0, TauCellPixels * (_demand > 500 ? 1.15 : 1.05));
                else if (_demand < 190 && frameMs < 40.0) TauCellPixels = Math.Max(BaseTauCellPixels, TauCellPixels * 0.985);
                return;
            }
            _frameMsAvg = _frameMsAvg <= 0 ? frameMs : _frameMsAvg * 0.9 + frameMs * 0.1;
            // The limit that matters is DEMAND (how many detailed nodes the view asks for), not what is
            // drawn right now: when demand exceeds the GPU cache, nodes get evicted before the set is
            // complete and the coarse base stays on screen indefinitely (seen in the logs: 1500+ nodes
            // wanted, 5 drawn, GPU cache full).
            Demand = _demand;
            if (!_stonesEnabled && _leafMisses == 0 && _demand > 0 && draw.Count > 0) _stonesEnabled = true;
            if (_demand > 260)
                TauCellPixels = Math.Min(64.0, TauCellPixels * (_demand > 500 ? 1.15 : 1.05));
            else if (_frameMsAvg > 75.0)
                TauCellPixels = Math.Min(48.0, TauCellPixels * (_frameMsAvg > 95.0 ? 1.08 : 1.03));
            else if (_demand < 190 && _frameMsAvg < 55.0)
                TauCellPixels = Math.Max(BaseTauCellPixels, TauCellPixels * 0.985);
        }

        private double _frameMsAvg;
        /// <summary>The page is redrawing from its idle timer: frame times are one-off measurements.</summary>
        public bool IdleThrottled;

        /// <summary>Finest zoom worth building / texturing at this distance (metres from the camera).
        /// Far ground is a few pixels wide however sharp it is: past 20 km z12 is plenty, past 30 km z10.</summary>
        public static int DistanceZoomCap(double distanceMeters)
        {
            if (distanceMeters > 30000.0) return 10;
            if (distanceMeters > 20000.0) return 12;
            return MaxZoom;
        }
        private Func<QNode, double> _dist;

        /// <summary>Coarse nodes (zoom <= this) are always built, so there is always a rough picture to
        /// fall back on while the detailed nodes load. Nodes in between are never built.</summary>
        public const int CoarseBaseZoom = 10;

        /// <summary>Walks straight down to the detail level this node's footprint needs (no intermediate
        /// levels are requested or built) and returns true when every visible part of it is covered by
        /// something drawn. A subtree that cannot be fully covered adds nothing; its nearest ancestor with
        /// a mesh then draws just that quarter, so a missing or evicted node only ever shows its coarser
        /// parent for that one quarter, never the whole group.</summary>
        private bool Visit(QNode n, Func<QNode, bool> isVisible, Func<QNode, double> cellPixels,
                           Func<QNode, double> distance, List<QNode> draw, List<int> masks)
        {
            if (!isVisible(n))
            {
                // Just outside the view: build what panning will need next so it is ready on arrival.
                // Only after the first complete picture: the cold open must not compete with it.
                if (_stonesEnabled && _isNear != null && _isNear(n)) Prefetch(n, cellPixels);
                return true;
            }
            n.LastUsedFrame = _frameNo;

            // Hysteresis: a node that was refined last frame stays refined until it is clearly
            // coarse enough (70% of the threshold). Without it the camera bobbing a few metres, or
            // a height-field update, flips nodes across the threshold every frame.
            double px = cellPixels(n);
            bool refine = n.Z < MaxZoom && n.Z < MeshZoomCap && px > (n.Refined ? TauCellPixels * 0.7 : TauCellPixels);
            if (refine && n.Z >= 10 && n.Z >= DistanceZoomCap(distance(n))) refine = false;     // too far for more detail
            n.Refined = refine;

            if (refine)
            {
                if (n.Children == null)
                {
                    n.Children = new QNode[4];
                    for (int i = 0; i < 4; i++)
                        n.Children[i] = GetNode(n.Z + 1, n.X * 2 + (i & 1), n.Y * 2 + (i >> 1), n);
                }

                // Only the rough base is built unconditionally. In-between levels are built ON DEMAND,
                // when a gap actually appears (see the urgent requests below).
                if (n.Gpu == null && n.Z <= CoarseBaseZoom)
                    Want(n, -1e9 + n.Z * 1e6 + TargetDistance(n));

                int mark = draw.Count;
                int holes = 0;
                for (int i = 0; i < 4; i++)
                {
                    QNode c = n.Children[i];
                    int before = draw.Count;
                    if (!Visit(c, isVisible, cellPixels, distance, draw, masks))
                    {
                        draw.RemoveRange(before, draw.Count - before);
                        masks.RemoveRange(before, masks.Count - before);
                        holes |= 1 << i;
                    }
                }
                if (holes == 0) return true;
                if (n.Gpu != null)
                {
                    draw.Add(n);
                    masks.Add(holes);
                    return true;
                }
                draw.RemoveRange(mark, draw.Count - mark);
                masks.RemoveRange(mark, masks.Count - mark);
                // A gap under a node with no mesh: build THIS level now, at top priority. It is the level
                // just above the missing detail, so its terrain tile is almost always already in memory
                // and it is ready within a frame or two - the gap then shows it, not the far coarser base.
                // Only once the first complete picture exists: on a cold open EVERY node on the chain has a
                // gap, so this would build all levels (the cascade through 6 LODs seen on opening the scene).
                if (_stonesEnabled && n.Z > CoarseBaseZoom) Want(n, -5e8 + TargetDistance(n));
                return false;
            }

            _demand++;
            EnsureBackdrop(n);
            if (n.Gpu != null)
            {
                draw.Add(n);
                masks.Add(0xF);
                return true;
            }
            Want(n, n.Z <= CoarseBaseZoom ? -1e9 + n.Z * 1e6 + TargetDistance(n) : TargetDistance(n));

            // This node's own mesh is not ready. Before falling back to a much coarser ancestor, use
            // any finer meshes still resident from before (zooming out, panning back): high detail
            // for a moment is far better than flashing the coarse base layer.
            int mark2 = draw.Count;
            if (CoverFromDescendants(n, isVisible, draw, masks)) return true;
            draw.RemoveRange(mark2, draw.Count - mark2);
            masks.RemoveRange(mark2, masks.Count - mark2);
            // Nothing resident covers this node: build its parent level urgently as the stepping stone.
            _leafMisses++;
            if (_stonesEnabled && n.Parent != null && n.Parent.Gpu == null && n.Parent.Z > CoarseBaseZoom)
                Want(n.Parent, -5e8 + TargetDistance(n.Parent));
            return false;
        }

        /// <summary>Keeps a few COARSER levels resident above every drawn leaf (3 and 6 levels up). Zooming
        /// out, the newly widened view needs meshes that were never built (the tree only builds the level the
        /// view asked for), so the first frames showed the z10 base layer - a flash of a low-res model. With
        /// these ancestors already built, the zoomed-out view has a decent mesh to draw immediately.
        /// Visit refreshes LastUsedFrame of every ancestor each frame, so they are not evicted. Built at the
        /// lowest priority, only after the first complete picture, and never when the queue is busy.</summary>
        private void EnsureBackdrop(QNode n)
        {
            if (!_stonesEnabled) return;
            QNode a = n;
            for (int up = 1; up <= 6 && a.Parent != null; up++)
            {
                a = a.Parent;
                if (up != 3 && up != 6) continue;
                if (a.Z <= CoarseBaseZoom) return;      // the base layer is always built anyway
                if (a.Gpu != null || a.Requested) continue;
                lock (_queueLock) { if (_queue.Count > 64) return; }
                Want(a, 2e5 + TargetDistance(a));
            }
        }

        private bool CoverFromDescendants(QNode n, Func<QNode, bool> isVisible, List<QNode> draw, List<int> masks)
        {
            if (n.Children == null) return false;
            for (int i = 0; i < 4; i++)
            {
                QNode c = n.Children[i];
                if (c == null || !isVisible(c)) continue;
                if (c.Gpu != null)
                {
                    c.LastUsedFrame = _frameNo;
                    draw.Add(c);
                    masks.Add(0xF);
                }
                else if (!CoverFromDescendants(c, isVisible, draw, masks))
                {
                    return false;       // a hole: the caller discards everything added and uses an ancestor
                }
            }
            return true;
        }

        /// <summary>Requests (never draws) the detail nodes for an area just outside the view: same
        /// refinement rule as the visible tree, low priority, and the nodes are marked recently used so
        /// they are not evicted before the camera gets there.</summary>
        private void Prefetch(QNode n, Func<QNode, double> cellPixels)
        {
            if (!_isNear(n)) return;
            n.LastUsedFrame = _frameNo;
            double px = cellPixels(n);
            // Prefetch one level COARSER than the visible detail (twice the cell size): enough that a
            // pan finds a rough mesh already there, and 4x fewer nodes than the visible rule asks for.
            if (n.Z < MaxZoom && n.Z < MeshZoomCap && px > TauCellPixels * 2.0 && !(n.Z >= 10 && n.Z >= DistanceZoomCap(_dist(n))) && !(PrefetchZoomCap != null && n.Z >= PrefetchZoomCap(n)))
            {
                if (n.Children == null)
                {
                    n.Children = new QNode[4];
                    for (int i = 0; i < 4; i++)
                        n.Children[i] = GetNode(n.Z + 1, n.X * 2 + (i & 1), n.Y * 2 + (i >> 1), n);
                }
                for (int i = 0; i < 4; i++) Prefetch(n.Children[i], cellPixels);
                return;
            }
            if (PrefetchHook != null) PrefetchHook(n);
            if (n.Gpu == null && !n.Requested && _prefetchBudget > 0)
            {
                lock (_queueLock) { if (_queue.Count > 64) return; }
                _prefetchBudget--;
                Want(n, PrefetchPriority != null ? PrefetchPriority(n) : 1e5 + TargetDistance(n));
            }
        }

        private Func<QNode, bool> _isNear;

        /// <summary>The deepest zoom the prefetch of a node may go to (the layer lowers it for the far part of the ring around the camera's target); null = no limit.</summary>
        public Func<QNode, int> PrefetchZoomCap;
        /// <summary>Called for every node the prefetch settles on, so the map textures for it can be asked for too.</summary>
        public Action<QNode> PrefetchHook;
        /// <summary>The loading priority of a prefetched node (smaller = sooner; the visible nodes have their distance in metres, so a value on that scale interleaves with them); null = after all visible ones, by distance from the target.</summary>
        public Func<QNode, double> PrefetchPriority;

        /// <summary>Distance in metres from the camera's look-at point (screen centre) to the node's
        /// footprint: the loading priority, so the middle of the screen sharpens first.</summary>
        private double TargetDistance(QNode n)
        {
            double dx = Math.Max(Math.Max(n.MinX - _targetX, 0.0), _targetX - n.MaxX);
            double dz = Math.Max(Math.Max(n.MinZ - _targetZ, 0.0), _targetZ - n.MaxZ);
            return Math.Sqrt(dx * dx + dz * dz);
        }

        private double _targetX, _targetZ;
        private int _demand, _leafMisses;
        public int Demand;
        // Stepping stones (see Visit) switch on after the first complete picture, never during the cold open.
        private bool _stonesEnabled;

        /// <summary>True once one complete picture (no holes) has been drawn.</summary>
        public bool PictureComplete { get { return _stonesEnabled; } }

        // Mesh builds ordered, by why: base layer / visible / stepping stone / prefetch.
        public int WantedBase, WantedVisible, WantedStone, WantedPrefetch;
        private int _prefetchBudget;

        private void Want(QNode n, double priority)
        {
            n.LastWantedFrame = _frameNo;
            n.Priority = priority;
            if (n.Requested) return;
            if (_clock.ElapsedMilliseconds < n.FailedUntilMs) return;
            n.Requested = true;
            if (priority <= -9e8) WantedBase++;
            else if (priority <= -4e8) WantedStone++;
            else if (priority >= 1e5) WantedPrefetch++;
            else WantedVisible++;
            lock (_queueLock)
            {
                _queue.Add(n);
                if (_workers < WorkerCount)
                {
                    _workers++;
                    LowPriorityWork.Run(WorkerLoop);
                }
            }
        }

        // ------------------------------------------------------------------ workers

        private void WorkerLoop()
        {
            try
            {
                while (true)
                {
                    QNode job = null;
                    lock (_queueLock)
                    {
                        // Drop requests nobody has asked for in a while (the camera moved on).
                        for (int i = _queue.Count - 1; i >= 0; i--)
                        {
                            if (_frameNo - _queue[i].LastWantedFrame > 15)
                            {
                                _queue[i].Requested = false;
                                _queue.RemoveAt(i);
                            }
                        }
                        int best = -1;
                        double bestP = double.MaxValue;
                        for (int i = 0; i < _queue.Count; i++)
                        {
                            // Jobs whose terrain tile is already in memory are instant (about 1 ms), so they
                            // go first; jobs that must fetch a tile are ordered by distance from screen centre.
                            double p = _queue[i].Priority - (TileReady(_queue[i]) ? 5e8 : 0.0);
                            if (p < bestP) { bestP = p; best = i; }
                        }
                        if (best < 0) { _workers--; return; }
                        job = _queue[best];
                        _queue.RemoveAt(best);
                    }

                    try { Build(job); }
                    catch (Exception ex)
                    {
                        job.Requested = false;
                        job.FailedUntilMs = _clock.ElapsedMilliseconds + 10000;
                        Terrain3DLog.Write("node " + job.Z + "/" + job.X + "/" + job.Y + " build EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                lock (_queueLock) _workers--;
                Terrain3DLog.Write("terrain worker died: " + ex);
            }
        }

        private bool TileReady(QNode n)
        {
            int zt = Math.Max(7, Math.Min(16, n.Z - 4));
            int d = n.Z - zt;
            Lazy<TerrainTileData> lazy;
            return _tiles.TryGetValue(Key(zt, n.X >> d, n.Y >> d), out lazy) && lazy.IsValueCreated && lazy.Value.Elev != null;
        }

        private void Build(QNode n)
        {
            int zt = Math.Max(7, Math.Min(16, n.Z - 4));
            int d = n.Z - zt;
            int tx = n.X >> d, ty = n.Y >> d;
            TerrainTileData tile = GetTile(zt, tx, ty);
            if (tile == null || tile.Elev == null)
            {
                n.Requested = false;
                n.FailedUntilMs = _clock.ElapsedMilliseconds + 8000;
                return;
            }

            var sw = Stopwatch.StartNew();
            int window = 512 >> d;
            int mask = (1 << d) - 1;
            int wx0 = (n.X & mask) * window, wy0 = (n.Y & mask) * window;
            TerrainChunk chunk = BuildMesh(n, tile.Elev, wx0, wy0, window / Cells);

            float lo = float.MaxValue, hi = float.MinValue;
            float[] v = chunk.Vertices;
            for (int i = 1; i < v.Length; i += TerrainChunk.FloatsPerVertex)
            {
                if (v[i] < lo) lo = v[i];
                if (v[i] > hi) hi = v[i];
            }
            n.MinY = lo; n.MaxY = hi;
            n.Cpu = chunk;
            _uploads.Enqueue(n);

            long ms = sw.ElapsedMilliseconds;
            int built = Interlocked.Increment(ref _meshesBuilt);
            Interlocked.Add(ref _meshMsTotal, ms);
            if (built <= 5 || built % 50 == 0)
                Terrain3DLog.Write("mesh #" + built + " z" + n.Z + " " + n.X + "," + n.Y + " (tile z" + zt + ") built in " + ms +
                                   " ms, avg " + (_meshMsTotal / built) + " ms");
        }

        private static float E(float[] e, int col, int row)
        {
            int c = col + 2, r = row + 2;
            if (c < 0) c = 0; else if (c > TerrainTileData.Size - 1) c = TerrainTileData.Size - 1;
            if (r < 0) r = 0; else if (r > TerrainTileData.Size - 1) r = TerrainTileData.Size - 1;
            return e[r * TerrainTileData.Size + c];
        }

        private static TerrainChunk BuildMesh(QNode n, float[] elev, int wx0, int wy0, int stride)
        {
            const int cells = Cells;
            const int side = cells + 1;
            int fpv = TerrainChunk.FloatsPerVertex;
            double cellX = (n.MaxX - n.MinX) / cells, cellZ = (n.MaxZ - n.MinZ) / cells;
            float skirt = (float)Math.Max(4.0, Math.Min(600.0, Math.Max(cellX, cellZ) * 1.5));

            int skirtVerts = 4 * cells * 2;
            var vertices = new float[(side * side + skirtVerts) * fpv];
            var indices = new ushort[cells * cells * 6 + 4 * cells * 6];

            int o = 0;
            for (int j = 0; j < side; j++)
            {
                int row = wy0 + j * stride;
                double z = n.MaxZ - j * cellZ;
                for (int i = 0; i < side; i++)
                {
                    int col = wx0 + i * stride;
                    float h = E(elev, col, row);
                    float dhdx = (E(elev, col + stride, row) - E(elev, col - stride, row)) / (float)(2 * cellX);
                    float dhdz = (E(elev, col, row - stride) - E(elev, col, row + stride)) / (float)(2 * cellZ);
                    float nx = -dhdx, ny = 1f, nz = -dhdz;
                    float inv = 1f / (float)Math.Sqrt(nx * nx + ny * ny + nz * nz);

                    vertices[o++] = (float)(n.MinX + i * cellX);
                    vertices[o++] = h;
                    vertices[o++] = (float)z;
                    vertices[o++] = nx * inv;
                    vertices[o++] = ny * inv;
                    vertices[o++] = nz * inv;
                    vertices[o++] = h;
                    vertices[o++] = i / (float)cells;
                    vertices[o++] = j / (float)cells;
                }
            }

            // Indices grouped by quadrant (q = row-half * 2 + column-half, the same order as the node's
            // children), so a parent can draw just the quarters its children do not cover yet.
            int k = 0;
            var rangeStart = new int[6];
            var blockStart = new int[17];
            int half = cells / 2, quarter = cells / 4;
            for (int q = 0; q < 4; q++)
            {
                rangeStart[q] = k;
                for (int s = 0; s < 4; s++)
                {
                    // Each quadrant is four 8x8-cell blocks, so a map texture can be chosen per block.
                    blockStart[q * 4 + s] = k;
                    int j0 = (q >> 1) * half + (s >> 1) * quarter, i0 = (q & 1) * half + (s & 1) * quarter;
                    for (int j = j0; j < j0 + quarter; j++)
                    {
                        for (int i = i0; i < i0 + quarter; i++)
                        {
                            ushort a = (ushort)(j * side + i), b = (ushort)(a + 1), c = (ushort)(a + side), dd = (ushort)(c + 1);
                            indices[k++] = a; indices[k++] = b; indices[k++] = c;
                            indices[k++] = b; indices[k++] = dd; indices[k++] = c;
                        }
                    }
                }
            }
            rangeStart[4] = k;
            blockStart[16] = k;

            // Skirts on all four edges: they hide the cracks where this node meets a neighbour of a
            // different detail level (same trick the rings used).
            int vBase = side * side;
            for (int s = 0; s < cells; s++)
            {
                AddSkirt(vertices, indices, ref o, ref k, ref vBase, s, s + 1, skirt);                                    // north: row 0
                AddSkirt(vertices, indices, ref o, ref k, ref vBase, cells * side + s, cells * side + s + 1, skirt);      // south: row 32
                AddSkirt(vertices, indices, ref o, ref k, ref vBase, s * side, (s + 1) * side, skirt);                    // west: col 0
                AddSkirt(vertices, indices, ref o, ref k, ref vBase, s * side + cells, (s + 1) * side + cells, skirt);    // east: col 32
            }

            rangeStart[5] = k;
            return new TerrainChunk
            {
                Vertices = vertices,
                Indices = indices,
                VertexCount = vBase,
                RangeStart = rangeStart,
                BlockStart = blockStart,
            };
        }

        private static void AddSkirt(float[] v, ushort[] idx, ref int o, ref int k, ref int vBase, int top1, int top2, float depth)
        {
            int fpv = TerrainChunk.FloatsPerVertex;
            for (int e = 0; e < 2; e++)
            {
                int src = (e == 0 ? top1 : top2) * fpv;
                for (int f = 0; f < fpv; f++)
                {
                    float value = v[src + f];
                    if (f == 1) value -= depth;
                    v[o++] = value;
                }
            }
            ushort t1 = (ushort)top1, t2 = (ushort)top2, b1 = (ushort)vBase, b2 = (ushort)(vBase + 1);
            idx[k++] = t1; idx[k++] = t2; idx[k++] = b1;
            idx[k++] = t2; idx[k++] = b2; idx[k++] = b1;
            vBase += 2;
        }

        // ------------------------------------------------------------------ terrain tiles

        private TerrainTileData GetTile(int zt, int tx, int ty)
        {
            long key = Key(zt, tx, ty);
            Lazy<TerrainTileData> lazy = _tiles.GetOrAdd(key,
                k => new Lazy<TerrainTileData>(() => LoadTile(zt, tx, ty), LazyThreadSafetyMode.ExecutionAndPublication));
            TerrainTileData t = lazy.Value;
            t.LastUsedMs = _clock.ElapsedMilliseconds;
            if (t.Elev == null)
            {
                // Failed: allow a later retry instead of caching the failure forever.
                if (t.LastUsedMs >= t.RetryAtMs)
                {
                    Lazy<TerrainTileData> removed;
                    _tiles.TryRemove(key, out removed);
                }
                return null;
            }
            EvictTiles();
            return t;
        }

        private TerrainTileData LoadTile(int zt, int tx, int ty)
        {
            var sw = Stopwatch.StartNew();
            string id = "terrain tile z" + zt + " " + tx + "," + ty;
            try
            {
                byte[] bytes = SourceTileDiskCache.TryLoad("elev", zt, tx, ty, TimeSpan.FromDays(7).Ticks);
                string src = bytes != null ? "disk" : "net";
                if (bytes == null)
                {
                    bytes = _store.GetElevationTileBytes(zt, tx, ty);
                }
                long fetchMs = sw.ElapsedMilliseconds;
                if (bytes == null) throw new InvalidOperationException("no data");

                SpriteImage img = _decoder.Decode(bytes);
                if (img == null || img.Width != TerrainTileData.Size || img.Height != TerrainTileData.Size)
                    throw new InvalidOperationException("bad tile image");

                var elev = new float[TerrainTileData.Size * TerrainTileData.Size];
                int[] px = img.Pixels;
                for (int i = 0; i < elev.Length; i++)
                {
                    int p = px[i];
                    elev[i] = (((p >> 16) & 0xFF) * 65536 + ((p >> 8) & 0xFF) * 256 + (p & 0xFF)) * HeightField.DefaultPrecision - 10000f;
                }

                int n = Interlocked.Increment(ref _tilesLoaded);
                Terrain3DLog.Write(id + ": " + src + " " + (bytes.Length / 1024) + " KB, fetch " + fetchMs + " ms, total " +
                                   sw.ElapsedMilliseconds + " ms (loaded #" + n + ")");
                int bit = 1 << zt;
                int old;
                do { old = _zoomMask; } while (Interlocked.CompareExchange(ref _zoomMask, old | bit, old) != old);
                return new TerrainTileData { Elev = elev, LastUsedMs = _clock.ElapsedMilliseconds };
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _tilesFailed);
                Terrain3DLog.Write(id + ": FAILED " + ex.GetType().Name + ": " + ex.Message + " (" + sw.ElapsedMilliseconds + " ms)");
                return new TerrainTileData { Elev = null, RetryAtMs = _clock.ElapsedMilliseconds + 15000 };
            }
        }

        private void EvictTiles()
        {
            if (_tiles.Count <= MaxCachedTiles) return;
            long oldestKey = 0, oldest = long.MaxValue;
            foreach (var kv in _tiles)
            {
                if (!kv.Value.IsValueCreated) continue;
                long used = kv.Value.Value.LastUsedMs;
                if (used < oldest) { oldest = used; oldestKey = kv.Key; }
            }
            if (oldest == long.MaxValue) return;
            Lazy<TerrainTileData> removed;
            _tiles.TryRemove(oldestKey, out removed);
        }

        public string Describe()
        {
            return "tree: " + DrawnCount + " drawn (demand " + Demand + "), " + NodeCount + " nodes, " + QueuedCount + " queued, " + TileCount +
                   " tiles (" + _tilesLoaded + " loaded, " + _tilesFailed + " failed), tau " + Math.Round(TauCellPixels, 1) + " px";
        }
    }
}
