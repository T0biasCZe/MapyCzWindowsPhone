using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using MapRender.Label;
using MapRender.Style;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Modules.Renderer;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>
    /// Supplies the 2D map's rasterised tiles as terrain textures: the renderer asks for tiles by
    /// web-Mercator z/x/y (decided by on-screen texel density, independent of the terrain mesh's level
    /// of detail), nearest the screen centre first, and collects finished CPU textures (with mip chains)
    /// to upload. Tiles come from the shared disk cache when the 2D map already drew them, otherwise
    /// they are rendered (GPU sink) and cached for both. No SharpDX types here. Dedicated threads,
    /// because pool threads are slow to appear on WP8.1.
    /// </summary>
    internal sealed class MapTileStreamer
    {
        public const int MinZoom = 10;      // the always-present coarse underlay; coarser tiles are never rendered
        public const int MaxZoom = 18;
        private const int WorkerCount = 2;
        private const long StaleMs = 1500;  // a queued request nobody has asked for this long is dropped

        public struct Ready
        {
            public long Key;
            public TerrainTexture Texture;
            public List<WorldLabel> Labels;     // the tile's point labels, already in world coordinates
            public List<WorldLine> Lines;       // the tile's road/trail name fragments, in world coordinates
        }

        private sealed class Req
        {
            public long Key;
            public int Z, X, Y;
            public double Priority;
            public long LastWantedMs;
        }

        private readonly object _lock = new object();       // queue state only - never held while doing work
        private readonly object _initLock = new object();   // backend (style) loading
        private readonly List<Req> _queue = new List<Req>();
        private readonly Dictionary<long, Req> _queued = new Dictionary<long, Req>();
        private readonly HashSet<long> _known = new HashSet<long>();            // queued, in flight, or delivered
        private readonly Dictionary<long, long> _failedUntil = new Dictionary<long, long>();
        private readonly ConcurrentQueue<Ready> _ready = new ConcurrentQueue<Ready>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private int _workers;
        private volatile bool _cancelled;

        private MapStyle _style;
        private RTTileStore _store;
        private RTImageDecoder _decoder;
        private readonly double _scale;

        /// <summary>Pixels per tile side (256 x the user's tile scale setting).</summary>
        public readonly int TileSize;

        public int Delivered;
        public int Failed;

        private readonly HeightField _field;

        /// <summary>The style this streamer renders; a later switch builds a new streamer instead.</summary>
        public readonly MapyCzWpClientRT.Core.MapStyleInfo StyleInfo;

        public MapTileStreamer(HeightField field)
        {
            _field = field;
            StyleInfo = MapyCzWpClientRT.Core.MapStyleSettings.Current;
            _scale = TileScaleSettings.Load();
            TileSize = (int)Math.Round(MapRender.Render.TileRenderer.OutputSize * _scale);
            // Parse the map style now, in the background, so the first tile does not wait for it
            // (it took 1.6-3.8 s, all of it after the map gate had opened).
            Task.Factory.StartNew(() =>
            {
                try { EnsureBackend(); }
                catch (Exception ex) { Terrain3DLog.Write("map streamer: style preload FAILED " + ex.GetType().Name + ": " + ex.Message); }
            }, TaskCreationOptions.LongRunning);
        }

        public int Queued { get { lock (_lock) return _queue.Count; } }

        /// <summary>Nothing queued, rendering, or waiting to be uploaded.</summary>
        public bool Idle { get { lock (_lock) return _queue.Count == 0 && _workers == 0 && _ready.IsEmpty; } }

        public static long Key(int z, int x, int y) { return ((long)z << 48) | ((long)x << 24) | (long)y; }

        public void Cancel() { _cancelled = true; }

        public bool TryDequeueReady(out Ready r) { return _ready.TryDequeue(out r); }

        /// <summary>The renderer dropped this texture (evicted): allow asking for it again.</summary>
        public void Forget(long key)
        {
            lock (_lock) _known.Remove(key);
        }

        /// <summary>Ask for a tile (called every frame for tiles that are needed); smaller priority =
        /// sooner. Already queued requests just get refreshed, so stale ones lapse.</summary>
        public void Request(int z, int x, int y, double priority)
        {
            long key = Key(z, x, y);
            long now = _clock.ElapsedMilliseconds;
            lock (_lock)
            {
                Req q;
                if (_queued.TryGetValue(key, out q))
                {
                    q.LastWantedMs = now;
                    q.Priority = priority;
                    return;
                }
                if (_known.Contains(key)) return;
                long until;
                if (_failedUntil.TryGetValue(key, out until))
                {
                    if (now < until) return;
                    _failedUntil.Remove(key);
                }
                q = new Req { Key = key, Z = z, X = x, Y = y, Priority = priority, LastWantedMs = now };
                _queue.Add(q);
                _queued[key] = q;
                _known.Add(key);
                if (_workers < WorkerCount && !_cancelled)
                {
                    _workers++;
                    Task.Factory.StartNew(WorkerLoop, TaskCreationOptions.LongRunning);
                }
            }
        }

        private Req TakeNext()
        {
            long now = _clock.ElapsedMilliseconds;
            lock (_lock)
            {
                // Drop requests nobody has asked for lately (the view moved on).
                for (int i = _queue.Count - 1; i >= 0; i--)
                {
                    Req r = _queue[i];
                    if (now - r.LastWantedMs > StaleMs)
                    {
                        _queue.RemoveAt(i);
                        _queued.Remove(r.Key);
                        _known.Remove(r.Key);
                    }
                }
                if (_queue.Count == 0) { _workers--; return null; }
                int best = 0;
                for (int i = 1; i < _queue.Count; i++)
                    if (_queue[i].Priority < _queue[best].Priority) best = i;
                Req pick = _queue[best];
                _queue.RemoveAt(best);
                _queued.Remove(pick.Key);
                return pick;
            }
        }

        /// <summary>Loads the map style once. Own lock, and the queue lock is NOT held: the UI thread
        /// takes that one every frame and must never wait for the style parse.</summary>
        private void EnsureBackend()
        {
            lock (_initLock)
            {
                if (_style != null) return;
                var sw = Stopwatch.StartNew();
                var store = new RTTileStore(StyleInfo);
                MapStyle style;
                using (var ms = new MemoryStream(store.GetStyleBytes()))
                    style = StyleReader.Load(ms);
                _store = store;
                _decoder = new RTImageDecoder();
                _style = style;
                Terrain3DLog.Write("map streamer: style loaded in " + sw.ElapsedMilliseconds + " ms (" + TileSize + "px tiles)");
            }
        }

        /// <summary>Point labels of one map tile -> world positions. Tile-local pixels (0..TileSize) map onto
        /// the tile's footprint. Labels reported from a tile's margin belong to the neighbour and are
        /// dropped, as is empty text. Numbers (house numbers, spot heights, road numbers) are kept: the style draws them.</summary>
        private List<WorldLabel> ConvertLabels(List<LabelCandidate> labels, int z, int tileX, int tileY)
        {
            if (labels == null) return null;
            var list = new List<WorldLabel>();
            foreach (LabelCandidate c in labels)
            {
                if (c.Kind != LabelGeometryKind.Point || string.IsNullOrWhiteSpace(c.Text)) continue;
                if (c.X < 0 || c.Y < 0 || c.X >= TileSize || c.Y >= TileSize) continue;
                double x, zz;
                _field.TileToLocal(z, tileX + c.X / (double)TileSize, tileY + c.Y / (double)TileSize, out x, out zz);
                ulong id = 1469598103934665603UL;
                foreach (char ch in c.Text) id = (id ^ ch) * 1099511628211UL;
                id = (id ^ (ulong)(long)Math.Round(x / 6.0)) * 1099511628211UL;
                id = (id ^ (ulong)(long)Math.Round(zz / 6.0)) * 1099511628211UL;

                list.Add(new WorldLabel
                {
                    Text = c.Text, FaceName = c.FaceName, Size = c.Size, WrapWidth = c.WrapWidth,
                    Fill = c.Fill, HaloFill = c.HaloFill, HaloRadius = c.HaloRadius, Margin = c.Margin,
                    Vertical = c.VerticalAlignment, Horizontal = c.HorizontalAlignment, Justify = c.JustifyAlignment,
                    DrawOrder = c.DrawOrderIndex, X = x, Z = zz, Id = id,
                });
            }
            return list;
        }

        /// <summary>Road and trail names: each Line candidate's polyline (global tile-pixel space) -> world metres.</summary>
        private List<WorldLine> ConvertLines(List<LabelCandidate> labels, int z, int tileX, int tileY)
        {
            if (labels == null) return null;
            List<WorldLine> list = null;
            double ox, oz, ex, ez;
            _field.TileToLocal(z, tileX, tileY, out ox, out oz);
            _field.TileToLocal(z, tileX + 1.0, tileY, out ex, out ez);
            double mpp = Math.Sqrt((ex - ox) * (ex - ox) + (ez - oz) * (ez - oz)) / TileSize;
            if (!(mpp > 0)) return null;
            foreach (LabelCandidate c in labels)
            {
                if (c.Kind != LabelGeometryKind.Line || string.IsNullOrWhiteSpace(c.Text) || c.Polyline == null || c.Polyline.Count < 2) continue;
                int n = c.Polyline.Count;
                var xs = new double[n];
                var zs = new double[n];
                for (int i = 0; i < n; i++)
                    _field.TileToLocal(z, c.Polyline[i].X / (double)TileSize, c.Polyline[i].Y / (double)TileSize, out xs[i], out zs[i]);
                if (list == null) list = new List<WorldLine>();
                list.Add(new WorldLine
                {
                    Text = c.Text, FaceName = c.FaceName, Size = c.Size, Fill = c.Fill, HaloFill = c.HaloFill, HaloRadius = c.HaloRadius,
                    Margin = c.Margin, MaxCharAngle = c.MaxCharAngleDeltaDegrees, RepeatDistance = c.RepeatDistance, PerpOffset = c.PerpendicularOffset,
                    DrawOrder = c.DrawOrderIndex, Zoom = z, X = xs, Z = zs, Mpp = mpp, TileSize = TileSize, Px = c.Polyline,
                });
            }
            return list;
        }

        private void WorkerLoop()
        {
            try
            {
                EnsureBackend();
            }
            catch (Exception ex)
            {
                Terrain3DLog.Write("map streamer: backend init FAILED " + ex);
                lock (_lock) _workers--;
                return;
            }

            while (!_cancelled)
            {
                Req r = TakeNext();
                if (r == null) return;
                var sw = Stopwatch.StartNew();
                try
                {
                    List<LabelCandidate> labels;
                    bool cached;
                    int[] px = TerrainDrapeLoader.GetTile(r.Z, _style, _store, _decoder, r.X, r.Y, _scale, TileSize, out labels, out cached);
                    TerrainTexture tex = TerrainDrapeLoader.BuildTexture(px, TileSize);
                    long ms = sw.ElapsedMilliseconds;
                    if (_cancelled) return;
                    _ready.Enqueue(new Ready { Key = r.Key, Texture = tex, Labels = ConvertLabels(labels, r.Z, r.X, r.Y), Lines = ConvertLines(labels, r.Z, r.X, r.Y) });
                    System.Threading.Interlocked.Increment(ref Delivered);
                    Terrain3DLog.Write("map tile z" + r.Z + "/" + r.X + "/" + r.Y + " ready in " + ms + " ms (" + (cached ? "cache" : "rendered") + ")");
                }
                catch (Exception ex)
                {
                    System.Threading.Interlocked.Increment(ref Failed);
                    lock (_lock)
                    {
                        _known.Remove(r.Key);
                        _failedUntil[r.Key] = _clock.ElapsedMilliseconds + 10000;
                    }
                    Terrain3DLog.Write("map tile z" + r.Z + "/" + r.X + "/" + r.Y + " EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                }
            }
            lock (_lock) _workers--;
        }
    }
}
