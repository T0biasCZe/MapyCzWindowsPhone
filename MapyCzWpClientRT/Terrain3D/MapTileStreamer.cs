using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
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
        public const int MaxZoom = 17;       // z18 was drawn from the same z16 data as z17: four times the tiles for no new detail
        private const int WorkerCount = 2;
        private const long StaleMs = 1500;  // a queued request nobody has asked for this long is dropped

        // Downloading is separate from rendering: these threads fetch the source data of the queued tiles (most wanted first) into the store's
        // memory, so a render thread rarely waits on the network and several downloads run side by side while the GPU renders.
        private const int DownloadWorkerCount = 4;

        // Giving up a half-done render (TileLoadingSettings.AbortFar): the tile has not been wanted for this long, it lies this far from the
        // camera's target (in camera distances, plus two of its own widths), and less than this much of it is drawn.
        // (A tile nobody has asked for for AbortUnwantedMs is, by then, outside the widened view, the prefetch ring and the route corridor.)
        private const long AbortUnwantedMs = 1500;
        private const double AbortDistanceFactor = 0.8;
        private const double AbortBeforeProgress = 0.6;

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
            public int Sources;             // 0 = not downloaded, 1 = downloading, 2 = here (or not needed)
            public volatile bool Cancelled; // the camera jumped away while this was being rendered: give it up at the next chance, whatever its progress
        }

        private readonly object _lock = new object();       // queue state only - never held while doing work
        private readonly object _initLock = new object();   // backend (style) loading
        private readonly List<Req> _queue = new List<Req>();
        private readonly Dictionary<long, Req> _queued = new Dictionary<long, Req>();
        private readonly HashSet<long> _known = new HashSet<long>();            // queued, in flight, or delivered
        private readonly Dictionary<long, long> _failedUntil = new Dictionary<long, long>();
        private readonly ConcurrentQueue<Ready> _ready = new ConcurrentQueue<Ready>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private int _workers, _downloaders;
        private readonly Dictionary<long, Req> _rendering = new Dictionary<long, Req>();      // being rendered now (still refreshed by Request)
        private volatile bool _cancelled;
        public int Aborted;

        // A camera target that moves further than this between two frames (search result, jump to a place, GPS fix far away) is a teleport, not a pan:
        // everything queued or half-rendered for the old place is now useless and would otherwise keep both render threads busy for seconds.
        private const double JumpMinMetres = 5000.0;
        private const double JumpCameraDistances = 4.0;

        // where the camera looks, for giving up far tiles (set every frame by the texture manager)
        private double _viewX, _viewZ, _viewDistance = 1e9;
        private bool _viewSet;
        public void SetView(double targetX, double targetZ, double cameraDistance)
        {
            int dropped = 0, cancelled = 0;
            double moved = 0;
            bool jumped = false;
            lock (_lock)
            {
                if (_viewSet)
                {
                    double dx = targetX - _viewX, dz = targetZ - _viewZ;
                    moved = Math.Sqrt(dx * dx + dz * dz);
                    jumped = moved > Math.Max(JumpMinMetres, JumpCameraDistances * cameraDistance);
                }
                _viewX = targetX; _viewZ = targetZ; _viewDistance = cameraDistance; _viewSet = true;
                if (jumped)
                {
                    // Queued requests are simply dropped (the renderer asks again, every frame, for what it needs now); a download of a dropped one
                    // stops after the file it is on.
                    foreach (Req q in _queue) { _queued.Remove(q.Key); _known.Remove(q.Key); q.Cancelled = true; dropped++; }
                    _queue.Clear();
                    // Renders in progress stop at their next check (no progress limit); the setting that switches giving up far tiles off keeps them.
                    if (TileLoadingSettings.AbortFar)
                        foreach (Req q in _rendering.Values) { q.Cancelled = true; cancelled++; }
                }
            }
            if (jumped)
                Terrain3DLog.Write("map streamer: camera jumped " + (moved / 1000.0).ToString("F1") + " km - dropped " + dropped + " queued tiles, cancelling " + cancelled + " in progress");
        }

        private MapStyle _style;
        private RTTileStore _store;
        private MapRender.Platform.IImageDecoder _decoder;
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
        public bool Idle { get { lock (_lock) return _queue.Count == 0 && _workers == 0 && _downloaders == 0 && _ready.IsEmpty; } }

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
                if (_queued.TryGetValue(key, out q) || _rendering.TryGetValue(key, out q))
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
                    LowPriorityWork.Run(WorkerLoop);
                }
                if (_downloaders < DownloadWorkerCount && !_cancelled)
                {
                    _downloaders++;
                    LowPriorityWork.Run(DownloadLoop);
                }
            }
        }

        /// <summary>A download thread: takes the most wanted queued tile whose data is not fetched yet and fetches it (the store keeps it in memory
        /// for the render). A tile already in the rendered-tile cache needs nothing.</summary>
        private void DownloadLoop()
        {
            try { EnsureBackend(); }
            catch { lock (_lock) _downloaders--; return; }
            var xs = new List<long>(); var ys = new List<long>();
            while (!_cancelled)
            {
                Req r = null;
                long now = _clock.ElapsedMilliseconds;
                lock (_lock)
                {
                    foreach (Req q in _queue)
                        if (q.Sources == 0 && now - q.LastWantedMs <= StaleMs && (r == null || q.Priority < r.Priority)) r = q;
                    if (r == null) { _downloaders--; return; }
                    r.Sources = 1;
                }
                try
                {
                    if (!DiskTileCache.Contains(r.Z, r.X, r.Y, _scale, _store.Style.Suffix))
                    {
                        xs.Clear(); ys.Clear();
                        int dataZ;
                        if (MapRender.Render.TileRenderer.SourceTilesFor(_style, r.Z, r.X, r.Y, (float)_scale, out dataZ, xs, ys))
                            for (int i = 0; i < xs.Count && !_cancelled && !r.Cancelled; i++) _store.GetBr4Bytes(dataZ, xs[i], ys[i]);
                    }
                }
                catch (Exception ex)
                {
                    Terrain3DLog.Write("map tile z" + r.Z + "/" + r.X + "/" + r.Y + ": download ahead failed " + ex.GetType().Name + ": " + ex.Message);
                }
                lock (_lock) { r.Sources = 2; Monitor.PulseAll(_lock); }
            }
            lock (_lock) _downloaders--;
        }

        private static readonly Req Waiting = new Req();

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
                // The most wanted tile whose data is here; else the most wanted one nobody is downloading (the render fetches it itself); else
                // everything left is being downloaded - wait a moment for one to arrive.
                int best = -1;
                for (int pass = 0; pass < 2 && best < 0; pass++)
                    for (int i = 0; i < _queue.Count; i++)
                    {
                        int st = _queue[i].Sources;
                        if (pass == 0 ? st != 2 : st != 0) continue;
                        if (best < 0 || _queue[i].Priority < _queue[best].Priority) best = i;
                    }
                if (best < 0) { Monitor.Wait(_lock, 100); return Waiting; }
                Req pick = _queue[best];
                _queue.RemoveAt(best);
                _queued.Remove(pick.Key);
                _rendering[pick.Key] = pick;
                return pick;
            }
        }

        /// <summary>Loads the map style once. Own lock, and the queue lock is NOT held: the UI thread
        /// takes that one every frame and must never wait for the style parse.</summary>
        // The parsed style, its tile store (which keeps the source tiles read so far in memory) and the image decoder are kept for the life of the app,
        // per style: every rebuild of the scene (a jump far across the map, back from another page, a style switch and back) makes a new streamer,
        // and parsing the style again took 3.8-4.1 s each time. All of it is only read afterwards, so streamers may share it.
        private sealed class Backend { public string StyleId; public MapStyle Style; public RTTileStore Store; public MapRender.Platform.IImageDecoder Decoder; }
        private static Backend _sharedBackend;
        private static readonly object _sharedLock = new object();

        private void EnsureBackend()
        {
            lock (_initLock)
            {
                if (_style != null) return;
                var sw = Stopwatch.StartNew();
                Backend b;
                bool reused;
                lock (_sharedLock)
                {
                    reused = _sharedBackend != null && _sharedBackend.StyleId == StyleInfo.Id;
                    if (!reused)
                    {
                        var store = new RTTileStore(StyleInfo);
                        MapStyle style;
                        using (var ms = new MemoryStream(store.GetStyleBytes()))
                            style = StyleReader.Load(ms);
                        _sharedBackend = new Backend { StyleId = StyleInfo.Id, Style = style, Store = store, Decoder = new CachingImageDecoder(new RTImageDecoder(), 6000000L, 400) };
                    }
                    b = _sharedBackend;
                }
                _store = b.Store;
                _decoder = b.Decoder;
                _style = b.Style;
                Terrain3DLog.Write("map streamer: style " + (reused ? "reused from the previous streamer" : "loaded") + " in " + sw.ElapsedMilliseconds + " ms (" + TileSize + "px tiles)");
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
                if (r == Waiting) continue;
                var sw = Stopwatch.StartNew();
                Req current = r;
                MapRender.Render.TileRenderer.AbortCheck = progress => ShouldAbort(current, progress);
                try
                {
                    List<LabelCandidate> labels;
                    bool cached;
                    int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
                    int[] px = MapTileRaster.GetTile(r.Z, _style, _store, _decoder, r.X, r.Y, _scale, TileSize, out labels, out cached);
                    long tileMs = sw.ElapsedMilliseconds;
                    if (current.Cancelled) throw new OperationCanceledException("the camera jumped away");     // finished too late to matter (still cached on disk)
                    TerrainTexture tex = MapTileRaster.BuildTexture(px, TileSize);
                    long ms = sw.ElapsedMilliseconds;
                    if (_cancelled) return;
                    var ready = new Ready { Key = r.Key, Texture = tex, Labels = ConvertLabels(labels, r.Z, r.X, r.Y), Lines = ConvertLines(labels, r.Z, r.X, r.Y) };
                    long convertedMs = sw.ElapsedMilliseconds;
                    _ready.Enqueue(ready);
                    System.Threading.Interlocked.Increment(ref Delivered);
                    // Where a tile's time went: getting the pixels, the mip chain, converting the labels - and the garbage collections that ran meanwhile
                    // (a collection stops every thread, so a long gap with nothing else in it points at one).
                    Terrain3DLog.Write("map tile z" + r.Z + "/" + r.X + "/" + r.Y + " ready in " + ms + " ms (" + (cached ? "cache" : "rendered") + ")" + WastedNote(r) +
                                       " [pixels " + tileMs + " + texture " + (ms - tileMs) + " + labels " + (convertedMs - ms) + " ms; GC +" +
                                       (GC.CollectionCount(0) - gc0) + "/" + (GC.CollectionCount(1) - gc1) + "/" + (GC.CollectionCount(2) - gc2) + "]");
                }
                catch (OperationCanceledException)
                {
                    // Given up (the view went far away): it may be asked for again later.
                    System.Threading.Interlocked.Increment(ref Aborted);
                    lock (_lock) _known.Remove(r.Key);
                    Terrain3DLog.Write("map tile z" + r.Z + "/" + r.X + "/" + r.Y + " ABORTED after " + sw.ElapsedMilliseconds + " ms (the view moved far away)");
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
                finally
                {
                    MapRender.Render.TileRenderer.AbortCheck = null;
                    lock (_lock) _rendering.Remove(r.Key);
                }
            }
            lock (_lock) _workers--;
        }

        /// <summary>Whether a render in progress should be given up: the setting is on, the tile is not even half drawn, nobody has asked for it
        /// for a few seconds, and it lies far from where the camera looks - a small pan never loses a tile that comes straight back into view.</summary>
        private bool ShouldAbort(Req r, double progress)
        {
            if (_cancelled || r.Cancelled) return true;     // the scene was replaced, or the camera jumped away
            if (progress >= AbortBeforeProgress || !TileLoadingSettings.AbortFar) return false;
            long unwanted; double distance, viewDistance, width;
            Measure(r, out unwanted, out distance, out viewDistance, out width);
            if (unwanted < AbortUnwantedMs) return false;
            return distance > viewDistance * AbortDistanceFactor + width;
        }

        /// <summary>How long nobody has asked for the tile, how far its centre is from where the camera looks, the camera distance and the tile's width (metres).</summary>
        private void Measure(Req r, out long unwanted, out double distance, out double viewDistance, out double width)
        {
            double vx, vz;
            lock (_lock) { unwanted = _clock.ElapsedMilliseconds - r.LastWantedMs; vx = _viewX; vz = _viewZ; viewDistance = _viewDistance; }
            double tx, tz, ex, ez;
            _field.TileToLocal(r.Z, r.X + 0.5, r.Y + 0.5, out tx, out tz);
            _field.TileToLocal(r.Z, r.X + 1.5, r.Y + 0.5, out ex, out ez);
            width = Math.Sqrt((ex - tx) * (ex - tx) + (ez - tz) * (ez - tz));
            distance = Math.Sqrt((tx - vx) * (tx - vx) + (tz - vz) * (tz - vz));
        }

        /// <summary>For the log: a finished tile that nobody wanted any more (the work was wasted, or the rule for giving up is too strict) says how far it was.</summary>
        private string WastedNote(Req r)
        {
            long unwanted; double distance, viewDistance, width;
            Measure(r, out unwanted, out distance, out viewDistance, out width);
            if (unwanted < AbortUnwantedMs) return "";
            return " - UNWANTED for " + (unwanted / 1000.0).ToString("F1") + " s, " + distance.ToString("F0") + " m from the view centre = "
                + (distance / Math.Max(1.0, viewDistance)).ToString("F2") + " camera distances (a tile is given up beyond " + AbortDistanceFactor.ToString("F1")
                + " + its width; the switch is " + (TileLoadingSettings.AbortFar ? "on" : "OFF") + ")";
        }
    }

    /// <summary>Runs a long background loop on a LOW-priority pool thread. The phone has two cores; the tile rendering, the height decoding and
    /// the label work used to run at normal priority, the same as the thread that draws the frames and handles the finger, so while tiles
    /// loaded the frame rate fell to 1 fps. At low priority they only get the time the frame loop leaves.</summary>
    internal static class LowPriorityWork
    {
        public static void Run(Action work)
        {
            try
            {
                var ignored = Windows.System.Threading.ThreadPool.RunAsync(delegate { work(); },
                    Windows.System.Threading.WorkItemPriority.Low);
            }
            catch (Exception)
            {
                System.Threading.Tasks.Task.Factory.StartNew(work, System.Threading.Tasks.TaskCreationOptions.LongRunning);
            }
        }
    }
}
