using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using MapRender.Label;
using MapyCzWpClientRT.Platform;
using Windows.ApplicationModel;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>One map text label with a fixed place in the world (local metres). Created from a map
    /// tile's LabelCandidate; shared between the placement worker and the UI thread.</summary>
    internal sealed class WorldLabel
    {
        public string Text, FaceName;
        public float Size, WrapWidth, HaloRadius, Margin;
        public uint Fill;
        public uint? HaloFill;
        public string Vertical, Horizontal, Justify;
        public int DrawOrder;
        public double X, Z;
        public volatile float Y;
        public ulong Id;
        public volatile LabelLayout Layout;     // built on the worker, in physical pixels
    }

    internal struct GlyphRef { public char Ch; public float PenX, Baseline; }

    /// <summary>A label's text laid out as glyph quads relative to its box's top-left corner.</summary>
    internal sealed class LabelLayout
    {
        public float W, H;                  // box size, physical pixels
        public float BoxOffX, BoxOffY;      // anchor -> box top-left
        public float SizePx;
        public int HaloPx;
        public GlyphRef[] Glyphs;
        public GlyphInfo[] Infos;           // parallel to Glyphs, valid for AtlasGen
        public int AtlasGen = -1;

        public void Resolve(GlyphAtlas3D atlas, string face)
        {
            int gen = atlas.Generation;
            for (int i = 0; i < Glyphs.Length; i++) Infos[i] = atlas.Get(face, SizePx, HaloPx, Glyphs[i].Ch);
            AtlasGen = gen;
        }
    }

    /// <summary>What the UI thread hands the placement worker: the camera and what is on screen.</summary>
    internal sealed class LabelSnapshot
    {
        public float[] ViewProj;            // row-major M11..M44 of view*proj (row-vector convention)
        public float EyeX, EyeY, EyeZ, Exaggeration, Curvature;
        public int Width, Height;
        public bool Ortho;
        public HashSet<long> InUse;         // map-texture tiles drawn recently (MapTileStreamer.Key)
        public float[] Obstacles;           // l,t,r,b of icons and summit labels that text must not cover
        public int ObstacleCount;
    }

    internal sealed class PlacementResult
    {
        public List<WorldLabel> Accepted = new List<WorldLabel>();
        public List<PlacedLine> Lines = new List<PlacedLine>();
        /// <summary>Published mid-pass: only ADDS names (nothing fades out because it is missing here).</summary>
        public bool Partial;
    }

    /// <summary>
    /// Stage 3B of the 3D text: map place names (point labels) from the tiles that texture the terrain.
    /// - Placement (which labels win) runs on ONE worker thread a few times a second, from a camera
    ///   snapshot: eligibility, projection, terrain occlusion, collision (the shared CollisionIndex, with
    ///   last pass's winners placed first plus extra clearance for newcomers).
    /// - Every frame the UI thread re-projects the winners' world anchors with the CURRENT camera and
    ///   emits glyph quads (<see cref="BuildQuads"/>), fading labels in and out over 150 ms.
    /// So text never slides off its place; only the accept/reject decision can be ~250 ms old.
    /// No SharpDX here; the renderer draws the quads.
    /// </summary>
    internal sealed partial class LabelSystem
    {
        public const int FloatsPerVertex = 12;      // x, y, u, v, fill rgba, halo rgba
        private const int MaxAccepted = 400;
        private const int MaxExamined = 2000;
        /// <summary>Label size relative to the style's size in tile pixels. In the top-down view a tile pixel is a screen
        /// pixel, so 1.0 gives the style's own size (the same as mapy.cz and the 2D map).</summary>
        private const float TextScale = 1.0f;
        private const float FadeMs = 150f;
        private const double SliceMs = 40.0, MaxPassMs = 3000.0;
        private const int SlicePauseMs = 8;
        public int StatSlices;
        private const float EarthRadius = 6371000f;

        private sealed class LabelTile
        {
            public int Z, X, Y;
            public WorldLabel[] Labels;
            public WorldLine[] Lines;       // fragments; joined into chains per zoom on the worker
        }

        private sealed class Shown
        {
            public WorldLabel Label;
            public float Alpha, Target;
        }

        public readonly GlyphAtlas3D Atlas = new GlyphAtlas3D();
        private readonly HeightField _field;
        private readonly IHeightSource _heights;
        private readonly float _uiScale;
        private readonly Action<string> _log;

        private readonly object _tileLock = new object();
        private readonly Dictionary<long, LabelTile> _tiles = new Dictionary<long, LabelTile>();
        public volatile int Version;

        private readonly object _reqLock = new object();
        private LabelSnapshot _pending;
        private readonly SemaphoreSlim _wake = new SemaphoreSlim(0);
        private bool _workerStarted;
        private volatile bool _cancelled;
        private volatile bool _busy;

        private volatile PlacementResult _result;
        private PlacementResult _applied;
        private readonly Dictionary<ulong, Shown> _shown = new Dictionary<ulong, Shown>();
        private readonly List<ulong> _drop = new List<ulong>();
        private double _lastFrameMs;

        // worker-only state
        private HashSet<ulong> _prevAccepted = new HashSet<ulong>();
        private readonly Dictionary<ulong, int> _occluded = new Dictionary<ulong, int>();
        private readonly CollisionIndex _collision = new CollisionIndex();
        /// <summary>POI icons and peak signs only: road names slide along their road to clear them (place names do not care).</summary>
        private readonly CollisionIndex _markers = new CollisionIndex();
        private int _markerCount;
        private bool _rasterizerReady;

        // stats
        public int StatCandidates, StatEligible, StatExamined, StatAccepted, StatShown, StatTiles;
        public double StatPassMs;
        public int Passes;
        public bool Busy { get { return _busy; } }

        public LabelSystem(HeightField field, IHeightSource heights, float uiScale, Action<string> log)
        {
            _field = field;
            _heights = heights;
            _uiScale = uiScale <= 0 ? 1f : uiScale;
            _log = log ?? (_ => { });
        }

        public void Cancel() { _cancelled = true; _wake.Release(); }

        // ---- tiles -------------------------------------------------------------------------

        public void AddTile(long key, int z, int x, int y, List<WorldLabel> labels, List<WorldLine> lines)
        {
            bool hasLabels = labels != null && labels.Count > 0, hasLines = lines != null && lines.Count > 0;
            if (!hasLabels && !hasLines) return;
            lock (_tileLock) _tiles[key] = new LabelTile
            {
                Z = z, X = x, Y = y,
                Labels = hasLabels ? labels.ToArray() : new WorldLabel[0],
                Lines = hasLines ? lines.ToArray() : null,
            };
            Version++;
        }

        public void RemoveTile(long key)
        {
            lock (_tileLock) _tiles.Remove(key);
            Version++;
        }

        // ---- placement (worker) -----------------------------------------------------------

        public bool RequestPass(LabelSnapshot s)
        {
            lock (_reqLock)
            {
                _pending = s;
                if (!_workerStarted)
                {
                    _workerStarted = true;
                    Task.Factory.StartNew(WorkerLoop, TaskCreationOptions.LongRunning);
                }
            }
            _wake.Release();
            return true;
        }

        private void WorkerLoop()
        {
            while (!_cancelled)
            {
                _wake.Wait();
                if (_cancelled) break;
                LabelSnapshot s;
                lock (_reqLock) { s = _pending; _pending = null; }
                if (s == null) continue;
                _busy = true;
                try { RunPass(s); }
                catch (Exception ex) { _log("label pass EXCEPTION " + ex.GetType().Name + ": " + ex.Message); }
                finally { _busy = false; }
            }
        }

        private struct Cand
        {
            public WorldLabel L;
            public float Sx, Sy, Dist;
            public bool Incumbent;
            public int TileZ;
        }

        // ---- 2D mode: incremental placement ---------------------------------------------------------------
        // Looking straight down, panning only translates the picture. So the decisions of the last pass stay
        // valid: collision is kept in a pan-invariant space (screen position minus the accumulated pan), the
        // placed names are kept, and a pass only decides the names that came into view - the strip at the edge
        // - and drops what left. Like the real engine, a name that lost its place stays decided (no re-arbitration
        // every pan), until it is far enough away to be forgotten. Rotation, zoom, new/lost tiles reset it.
        private sealed class EpochPoint { public WorldLabel L; public Collidable Col; public float RefX, RefY; public int TileZ; }
        internal sealed class EpochLine { public PlacedLine P; public Collidable Col; public LineInst I; public float RefX, RefY; }
        private float[] _epochVp;
        private int _epochW, _epochH;
        private HashSet<long> _epochTiles = new HashSet<long>();
        private readonly Dictionary<ulong, EpochPoint> _epPoints = new Dictionary<ulong, EpochPoint>();
        private readonly Dictionary<ulong, EpochLine> _epLines = new Dictionary<ulong, EpochLine>();
        private readonly Dictionary<ulong, float[]> _decPoints = new Dictionary<ulong, float[]>();
        private readonly Dictionary<ulong, float[]> _decLines = new Dictionary<ulong, float[]>();
        private bool _gatherSkipDecided;
        public int StatKept, StatDropped, StatForgotten;
        public bool Incremental;

        private void ResetEpoch()
        {
            _epochVp = null;
            _epPoints.Clear(); _epLines.Clear(); _decPoints.Clear(); _decLines.Clear();
        }

        /// <summary>The view differs from the epoch's only by a pan: same size, same scale/rotation. offX/offY is
        /// how far the picture moved (px); collision space = screen position - offset.</summary>
        private bool EpochCompatible(LabelSnapshot s, out float offX, out float offY)
        {
            offX = offY = 0f;
            if (!s.Ortho || _epochVp == null || _epochW != s.Width || _epochH != s.Height) return false;
            float scale = Math.Max(Math.Max(Math.Abs(_epochVp[0]), Math.Abs(_epochVp[1])), Math.Max(Math.Abs(_epochVp[8]), Math.Abs(_epochVp[9])));
            float tol = 1e-4f * Math.Max(scale, 1e-9f);
            int[] idx = { 0, 1, 3, 4, 5, 7, 8, 9, 11, 15 };
            foreach (int i in idx) if (Math.Abs(_epochVp[i] - s.ViewProj[i]) > tol) return false;
            float rx, ry, cx, cy, w1, w2;
            if (!Project(_epochVp, 0f, 0f, 0f, s.Width, s.Height, out rx, out ry, out w1)) return false;
            if (!Project(s.ViewProj, 0f, 0f, 0f, s.Width, s.Height, out cx, out cy, out w2)) return false;
            offX = cx - rx; offY = cy - ry;
            return true;
        }

        /// <summary>Own tile in use and no finer tile in use at this spot.</summary>
        private bool StillEligible(LabelSnapshot s, int tz, double x, double z)
        {
            double tx, ty;
            _field.LocalToTile(tz, x, z, out tx, out ty);
            if (!s.InUse.Contains(MapTileStreamer.Key(tz, (int)Math.Floor(tx), (int)Math.Floor(ty)))) return false;
            for (int zf = tz + 1; zf <= MapTileStreamer.MaxZoom; zf++)
            {
                _field.LocalToTile(zf, x, z, out tx, out ty);
                if (s.InUse.Contains(MapTileStreamer.Key(zf, (int)Math.Floor(tx), (int)Math.Floor(ty)))) return false;
            }
            return true;
        }

        private static bool InKeepRegion(float refX, float refY, float offX, float offY, int w, int h)
        {
            float x = refX + offX, y = refY + offY;
            return x > -0.5f * w && x < 1.5f * w && y > -0.5f * h && y < 1.5f * h;
        }

        private void EnsureRasterizer()
        {
            if (_rasterizerReady) return;
            _rasterizerReady = true;
            string fontsRoot = Package.Current.InstalledLocation.Path + "\\Assets\\Fonts\\";
            var r = new DirectWriteGlyphRasterizer(fontsRoot, msg => _log(msg));
            r.PreloadFaces();       // single-threaded, before any concurrent use (see PreloadFaces)
            Atlas.SetRasterizer(r);
        }

        private bool Project(float[] m, float x, float y, float z, int w, int h, out float sx, out float sy, out float cw)
        {
            float cx = x * m[0] + y * m[4] + z * m[8] + m[12];
            float cy = x * m[1] + y * m[5] + z * m[9] + m[13];
            cw = x * m[3] + y * m[7] + z * m[11] + m[15];
            if (cw <= 0.0001f) { sx = sy = 0; return false; }
            sx = (cx / cw * 0.5f + 0.5f) * w;
            sy = (0.5f - cy / cw * 0.5f) * h;
            return true;
        }

        private float Drop(LabelSnapshot s, float x, float z)
        {
            float dx = x - s.EyeX, dz = z - s.EyeZ;
            return s.Curvature * (dx * dx + dz * dz) * (0.5f / EarthRadius);
        }

        private bool IsOccluded(LabelSnapshot s, float x, float y, float z)
        {
            if (s.Ortho) return false;
            const int steps = 20;
            float ty = (y - Drop(s, x, z)) * s.Exaggeration;
            for (int i = 1; i < steps; i++)
            {
                float t = i / (float)steps;
                if (t > 0.97f) break;
                float px = s.EyeX + (x - s.EyeX) * t, pz = s.EyeZ + (z - s.EyeZ) * t;
                float py = s.EyeY + (ty - s.EyeY) * t;
                float ground = (_heights.HeightAt(px, pz) - Drop(s, px, pz)) * s.Exaggeration;
                if (py < ground - 4f) return true;
            }
            return false;
        }

        private void RunPass(LabelSnapshot s)
        {
            var clock = Stopwatch.StartNew();
            StatSlices = 0;
            _bentLogBudget = (Passes % 4 == 1) ? 3 : 0;
            EnsureRasterizer();

            var tiles = new List<LabelTile>();
            int totalTiles;
            lock (_tileLock)
            {
                totalTiles = _tiles.Count;
                foreach (var kv in _tiles)
                    if (s.InUse.Contains(kv.Key)) tiles.Add(kv.Value);
            }

            // 2D: is this pass only a pan of the last one? Then keep its placements and decide only what is new.
            float offX = 0f, offY = 0f;
            bool incremental = false;
            var tileKeys = new HashSet<long>();
            foreach (LabelTile t in tiles) tileKeys.Add(MapTileStreamer.Key(t.Z, t.X, t.Y));
            if (s.Ortho)
            {
                if (EpochCompatible(s, out offX, out offY)) incremental = true;       // tiles coming and going are handled per name below
                else { ResetEpoch(); offX = offY = 0f; _epochVp = (float[])s.ViewProj.Clone(); _epochW = s.Width; _epochH = s.Height; }
                _epochTiles = tileKeys;
            }
            else { ResetEpoch(); _epochTiles = tileKeys; }
            Incremental = incremental;
            StatKept = StatDropped = StatForgotten = 0;
            if (incremental)
            {
                var dead = new List<ulong>();
                bool freed = false;         // something that may have blocked a rejected name is gone: try the rejected ones again
                foreach (var kv in _epPoints)
                {
                    EpochPoint p = kv.Value;
                    bool inRegion = InKeepRegion(p.RefX, p.RefY, offX, offY, s.Width, s.Height);
                    if (!inRegion || !StillEligible(s, p.TileZ, p.L.X, p.L.Z)) { dead.Add(kv.Key); if (inRegion) freed = true; }
                }
                foreach (ulong id in dead) { _epPoints.Remove(id); _decPoints.Remove(id); }      // decided again if it comes back
                StatDropped += dead.Count; dead.Clear();
                foreach (var kv in _epLines)
                {
                    EpochLine e = kv.Value;
                    bool inRegion = InKeepRegion(e.RefX, e.RefY, offX, offY, s.Width, s.Height);
                    if (!inRegion || !StillEligible(s, e.I.L.Zoom, e.I.AnchorX, e.I.AnchorZ)) { dead.Add(kv.Key); if (inRegion) freed = true; }
                }
                foreach (ulong id in dead) { _epLines.Remove(id); _decLines.Remove(id); }
                StatDropped += dead.Count;
                if (freed) { _decPoints.Clear(); _decLines.Clear(); }
                var forget = new List<ulong>();
                foreach (var kv in _decPoints) if (!InKeepRegion(kv.Value[0], kv.Value[1], offX, offY, s.Width, s.Height)) forget.Add(kv.Key);
                foreach (ulong id in forget) _decPoints.Remove(id);
                StatForgotten += forget.Count; forget.Clear();
                foreach (var kv in _decLines) if (!InKeepRegion(kv.Value[0], kv.Value[1], offX, offY, s.Width, s.Height)) forget.Add(kv.Key);
                foreach (ulong id in forget) _decLines.Remove(id);
                StatForgotten += forget.Count;
            }
            StatKept = _epPoints.Count + _epLines.Count;

            var cands = new List<Cand>();
            int candidates = 0;
            foreach (LabelTile tile in tiles)
            {
                foreach (WorldLabel l in tile.Labels)
                {
                    candidates++;
                    // A finer tile in use at this spot owns the labels there.
                    bool finer = false;
                    for (int zf = tile.Z + 1; zf <= MapTileStreamer.MaxZoom && !finer; zf++)
                    {
                        double tx, ty;
                        _field.LocalToTile(zf, l.X, l.Z, out tx, out ty);
                        if (s.InUse.Contains(MapTileStreamer.Key(zf, (int)Math.Floor(tx), (int)Math.Floor(ty)))) finer = true;
                    }
                    if (finer) continue;

                    l.Y = _heights.HeightAt(l.X, l.Z) + 6f;
                    float sx, sy, cw;
                    if (!Project(s.ViewProj, (float)l.X, (l.Y - Drop(s, (float)l.X, (float)l.Z)) * s.Exaggeration, (float)l.Z, s.Width, s.Height, out sx, out sy, out cw)) continue;
                    if (sx < -0.15f * s.Width || sx > 1.15f * s.Width || sy < -0.15f * s.Height || sy > 1.15f * s.Height) continue;

                    if (incremental && (_epPoints.ContainsKey(l.Id) || _decPoints.ContainsKey(l.Id))) continue;
                    cands.Add(new Cand { L = l, Sx = sx, Sy = sy, Dist = cw, Incumbent = _prevAccepted.Contains(l.Id), TileZ = tile.Z });
                }
            }
            int eligible = cands.Count;

            cands.Sort((a, b) =>
            {
                if (a.Incumbent != b.Incumbent) return a.Incumbent ? -1 : 1;
                int c = a.L.DrawOrder.CompareTo(b.L.DrawOrder);
                if (c != 0) return c;
                c = a.Dist.CompareTo(b.Dist);
                return c != 0 ? c : a.L.Id.CompareTo(b.L.Id);
            });

            _collision.Reset(s.Width, s.Height);
            _markers.Reset(s.Width, s.Height);
            _markerCount = s.ObstacleCount;
            for (int i = 0; i < s.ObstacleCount; i++)
            {
                float l = s.Obstacles[i * 4] - offX, t = s.Obstacles[i * 4 + 1] - offY, r = s.Obstacles[i * 4 + 2] - offX, b = s.Obstacles[i * 4 + 3] - offY;
                _markers.AddObstacle(new Collidable
                {
                    Boxes = new[] { CollisionQuad.AxisAligned(l, t, r - l, b - t) },
                    Margin = 2f, StaticOrder = 0, Layer = 0, CanCollideWith = ~0,
                });
            }

            var result = new PlacementResult();
            var newAccepted = new HashSet<ulong>();
            int examined = 0;
            var lineState = new LinePassState { OffX = offX, OffY = offY };
            // What the last pass placed and is still valid goes in first, as fixed obstacles (it keeps its place).
            foreach (var kv in _epPoints)
            {
                _collision.AddObstacle(kv.Value.Col);
                result.Accepted.Add(kv.Value.L);
                newAccepted.Add(kv.Key);
            }
            foreach (var kv in _epLines)
            {
                _collision.AddObstacle(kv.Value.Col);
                result.Lines.Add(kv.Value.P);
                lineState.Seen.Add(kv.Key);
                lineState.NewPrev.Add(kv.Key);
                List<double[]> list;
                if (!lineState.KeptByText.TryGetValue(kv.Value.P.Text, out list)) { list = new List<double[]>(); lineState.KeptByText[kv.Value.P.Text] = list; }
                list.Add(new[] { kv.Value.I.AnchorX, kv.Value.I.AnchorZ });
            }

            // Place names and road names compete in ONE order, as on the 2D map: on screen last pass first,
            // then the style's draw order, then nearest. Points are cheap; road names have a time budget.
            StatLinesCandidates = StatLinesPlaced = StatLinesRejFlat = StatLinesRejBend = StatLinesRejOcc = StatLinesRejCollide = 0;
            StatLinesTried = StatLinesDup = StatLinesRejEnd = StatLinesSlid = 0; StatLinesLayoutOnlyMs = StatLinesCollideMs = 0;
            _gatherSkipDecided = incremental;
            List<LineCand> lineCands = LinesEnabled ? GatherLines(s, tiles) : new List<LineCand>();
            var lineClock = new Stopwatch();
            var pointClock = new Stopwatch();
            int pi = 0, li = 0;
            // Time-sliced: every SliceMs of work, publish what is placed so far (it shows up on the next frame)
            // and pause briefly so the render and loader threads get the cores; then carry on with the SAME pass.
            // Nothing is dropped for lack of time; a long pass just fills the screen in batches.
            var slice = Stopwatch.StartNew();
            while (true)
            {
                if (slice.Elapsed.TotalMilliseconds > SliceMs)
                {
                    _result = new PlacementResult { Accepted = new List<WorldLabel>(result.Accepted), Lines = new List<PlacedLine>(result.Lines), Partial = true };
                    StatSlices++;
                    Task.Delay(SlicePauseMs).Wait();
                    if (_cancelled) return;
                    slice.Restart();
                }
                if (clock.Elapsed.TotalMilliseconds > MaxPassMs) break;        // safety net only
                bool pointsOpen = pi < cands.Count && result.Accepted.Count < MaxAccepted && examined < MaxExamined;
                bool linesOpen = li < lineCands.Count && result.Lines.Count < MaxLineAccepted &&
                                 lineState.Examined < MaxLineExamined;
                if (!pointsOpen && !linesOpen) break;
                bool takePoint;
                if (!linesOpen) takePoint = true;
                else if (!pointsOpen) takePoint = false;
                else
                {
                    Cand pc = cands[pi];
                    LineCand lc = lineCands[li];
                    if (pc.Incumbent != lc.Incumbent) takePoint = pc.Incumbent;
                    else if (pc.L.DrawOrder != lc.I.L.DrawOrder) takePoint = pc.L.DrawOrder < lc.I.L.DrawOrder;
                    else takePoint = pc.Dist <= lc.Dist;
                }

                if (!takePoint)
                {
                    lineClock.Start();
                    LineCand taken = lineCands[li++];
                    if (TryLine(s, taken, result, lineState)) _decLines[taken.I.Id] = new[] { taken.Sx - offX, taken.Sy - offY };
                    lineClock.Stop();
                    continue;
                }

                pointClock.Start();
                Cand c = cands[pi++];
                WorldLabel l = c.L;
                if (newAccepted.Contains(l.Id)) { pointClock.Stop(); continue; }        // the same label reported by two tiles
                examined++;

                LabelLayout layout = l.Layout;
                if (layout == null) { layout = BuildLayout(l); l.Layout = layout; }
                if (layout == null || layout.Glyphs.Length == 0) { pointClock.Stop(); continue; }

                // Behind a ridge: hidden only after two passes in a row agree (a flapping ridge edge must
                // not blink the name), shown again after one.
                bool occluded = IsOccluded(s, (float)l.X, l.Y, (float)l.Z);
                if (occluded)
                {
                    int n;
                    _occluded.TryGetValue(l.Id, out n);
                    _occluded[l.Id] = ++n;
                    if (!(c.Incumbent && n < 2)) { pointClock.Stop(); continue; }
                }
                else _occluded.Remove(l.Id);

                float left = c.Sx - offX + layout.BoxOffX, top = c.Sy - offY + layout.BoxOffY;
                var collidable = new Collidable
                {
                    Boxes = new[] { CollisionQuad.AxisAligned(left, top, layout.W, layout.H) },
                    // Newcomers need 4 px more clearance than incumbents: perspective makes collisions drift
                    // as the camera moves, and two labels that just touch must not take turns.
                    Margin = (l.Margin > 0 ? l.Margin : CollisionIndex.DefaultMargin) + (c.Incumbent ? 0f : 4f),
                    StaticOrder = CollisionIndex.PackStaticOrder(0, (uint)Math.Max(0, l.DrawOrder), (uint)(l.Id & 0x7FFFFFFFUL)),
                    Layer = 0, CanCollideWith = ~0,
                };
                _decPoints[l.Id] = new[] { c.Sx - offX, c.Sy - offY };      // decided (placed or beaten); a layout failure is not
                if (!_collision.TryPlace(collidable)) { pointClock.Stop(); continue; }

                // Make sure the glyphs are in the atlas before the UI thread asks for them.
                if (layout.AtlasGen != Atlas.Generation) layout.Resolve(Atlas, l.FaceName);
                result.Accepted.Add(l);
                newAccepted.Add(l.Id);
                if (s.Ortho) _epPoints[l.Id] = new EpochPoint { L = l, Col = collidable, TileZ = c.TileZ, RefX = c.Sx - offX, RefY = c.Sy - offY };
                pointClock.Stop();
            }
            if (s.Ortho) foreach (EpochLine e in lineState.Added) _epLines[e.P.Id] = e;
            _prevLines = lineState.NewPrev;
            PendingSample = lineState.Sample;
            StatLinesPlaced = result.Lines.Count;
            StatLinesLayoutMs = lineClock.Elapsed.TotalMilliseconds;
            StatPointsMs = pointClock.Elapsed.TotalMilliseconds;
            _prevAccepted = newAccepted;
            _result = result;

            Passes++;
            StatCandidates = candidates; StatEligible = eligible; StatExamined = examined;
            StatAccepted = result.Accepted.Count; StatTiles = tiles.Count;
            StatPassMs = clock.Elapsed.TotalMilliseconds;
            if (Passes % 8 == 1)
                _log("labels pass #" + Passes + ": " + tiles.Count + "/" + totalTiles + " tiles in use, " + candidates + " candidates, " +
                     eligible + " eligible, " + examined + " examined, " + result.Accepted.Count + " placed, " +
                     StatPassMs.ToString("0.0") + " ms in " + (StatSlices + 1) + " slices" + (Incremental ? " INCREMENTAL kept " + StatKept + " dropped " + StatDropped + " forgot " + StatForgotten : "") + ", atlas " + Atlas.Count + " glyphs (" + Atlas.Resets + " resets); points " + StatPointsMs.ToString("0") + " ms; lines (build " + StatLinesBuildMs.ToString("0") + " ms/" + StatLinesBuilt +
                     " zooms joined, gather " + StatLinesGatherMs.ToString("0") + ", layout " + StatLinesLayoutMs.ToString("0") + " = lay " + StatLinesLayoutOnlyMs.ToString("0") +
                     " + collide " + StatLinesCollideMs.ToString("0") + "; tried " + StatLinesTried + ", dup " + StatLinesDup + ", atlas misses " + Atlas.Misses +
                     " in " + Atlas.MissMs.ToString("0") + " ms, " + StatLinesCopies + " duplicate fragments dropped, " + StatLinesSlid + " slid off icons) " +
                     StatLinesPlaced + " placed of " + StatLinesCandidates + " (flat " + StatLinesRejFlat + ", bent " + StatLinesRejBend +
                     ", off-end " + StatLinesRejEnd + ", hidden " + StatLinesRejOcc + ", collide " + StatLinesRejCollide + ")");
            if (Passes % 8 == 1 && PendingSample != null) _log(PendingSample);
            if (Passes % 8 == 1) Atlas.ResetMissStats();
        }

        // ---- layout (physical pixels) -------------------------------------------------------

        private LabelLayout BuildLayout(WorldLabel l)
        {
            float sizePx = (float)Math.Round(l.Size * TextScale * 2f) / 2f;
            if (sizePx < 6f || string.IsNullOrEmpty(l.Text)) return null;
            int haloPx = (l.HaloFill.HasValue && l.HaloRadius > 0) ? (int)Math.Max(1, Math.Min(3, Math.Round(l.HaloRadius * TextScale))) : 0;

            string wrapped = Wrap(l, sizePx);
            string[] lines = wrapped.Split('\n');
            float lineH = sizePx * 1.15f, ascent = sizePx * 0.9f;

            var widths = new float[lines.Length];
            float maxW = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                widths[i] = LineWidth(lines[i], l.FaceName, sizePx);
                if (widths[i] > maxW) maxW = widths[i];
            }
            if (maxW <= 0) return null;

            var glyphs = new List<GlyphRef>(wrapped.Length);
            for (int i = 0; i < lines.Length; i++)
            {
                float pen = 0;
                if (l.Justify == "right") pen = maxW - widths[i];
                else if (l.Justify != "left") pen = (maxW - widths[i]) * 0.5f;
                char prev = '\0';
                foreach (char ch in lines[i])
                {
                    float adv = Atlas.MeasureAdvance(l.FaceName, sizePx, prev, ch);
                    if (!char.IsWhiteSpace(ch)) glyphs.Add(new GlyphRef { Ch = ch, PenX = pen, Baseline = i * lineH + ascent });
                    pen += adv;
                    prev = ch;
                }
            }

            float boxW = maxW, boxH = lines.Length * lineH;
            return new LabelLayout
            {
                W = boxW, H = boxH, SizePx = sizePx, HaloPx = haloPx,
                BoxOffX = l.Horizontal == "left" ? -boxW : (l.Horizontal == "right" ? 0f : -boxW / 2f),
                BoxOffY = l.Vertical == "top" ? -boxH : (l.Vertical == "bottom" ? 0f : -boxH / 2f),
                Glyphs = glyphs.ToArray(),
                Infos = new GlyphInfo[glyphs.Count],
            };
        }

        private float LineWidth(string line, string face, float sizePx)
        {
            float w = 0;
            char prev = '\0';
            foreach (char ch in line)
            {
                w += Atlas.MeasureAdvance(face, sizePx, prev, ch);
                prev = ch;
            }
            return w;
        }

        /// <summary>The real engine's line-breaking rule, as in the 2D map's WrapText: break only AT a
        /// space, and only once the width since the line start already exceeds wrap-width.</summary>
        private string Wrap(WorldLabel l, float sizePx)
        {
            string text = l.Text;
            if (l.WrapWidth <= 0 || text.IndexOf(' ') < 0) return text;
            float wrapWidth = l.WrapWidth * TextScale;

            var sb = new System.Text.StringBuilder(text.Length + 4);
            int lineStart = 0, lastBreakEnd = 0;
            double fromStart = 0, fromBreak = 0;
            Action<int, int> emit = (from, to) =>
            {
                if (sb.Length > 0) sb.Append('\n');
                if (to > from) sb.Append(text, from, to - from);
            };
            int e = 0;
            while (e < text.Length)
            {
                char ch = text[e];
                if (ch == '\n')
                {
                    emit(lineStart, e);
                    e++;
                    lineStart = lastBreakEnd = e;
                    fromStart = fromBreak = 0;
                    continue;
                }
                if (ch == ' ' && fromStart > wrapWidth)
                {
                    if (lineStart == lastBreakEnd)
                    {
                        emit(lineStart, e);
                        e++;
                        lineStart = lastBreakEnd = e;
                        fromStart = fromBreak = 0;
                        continue;
                    }
                    emit(lineStart, lastBreakEnd - 1);
                    lineStart = lastBreakEnd;
                    fromStart = fromBreak;
                    continue;
                }
                float adv = Atlas.MeasureAdvance(l.FaceName, sizePx, '\0', ch);
                fromStart += adv;
                fromBreak += adv;
                e++;
                if (ch == ' ') { lastBreakEnd = e; fromBreak = 0; }
            }
            emit(lineStart, text.Length);
            return sb.ToString();
        }

        // ---- per frame (UI thread) ----------------------------------------------------------

        /// <summary>Re-projects every shown label with the current camera and writes its glyph quads as
        /// 12-float vertices (4 per quad). Returns the quad count.</summary>
        public int BuildQuads(float[] vp, float eyeX, float eyeZ, float exaggeration, float curvature, int width, int height,
                              double nowMs, float[] verts, int maxQuads)
        {
            PlacementResult res = _result;
            if (res != _applied)
            {
                _applied = res;
                if (!res.Partial) foreach (var kv in _shown) kv.Value.Target = 0;
                foreach (WorldLabel l in res.Accepted)
                {
                    Shown sh;
                    if (!_shown.TryGetValue(l.Id, out sh)) { sh = new Shown { Label = l, Alpha = 0f }; _shown[l.Id] = sh; }
                    sh.Label = l;
                    sh.Target = 1;
                }
            }

            int buildMax = maxQuads / 2;          // every glyph is drawn twice: all halos first, then all fills
            float dt = _lastFrameMs > 0 ? (float)Math.Min(100.0, nowMs - _lastFrameMs) : 16f;
            _lastFrameMs = nowMs;
            float step = dt / FadeMs;

            int quads = 0;
            _drop.Clear();
            foreach (var kv in _shown)
            {
                Shown sh = kv.Value;
                if (sh.Alpha < sh.Target) sh.Alpha = Math.Min(sh.Target, sh.Alpha + step);
                else if (sh.Alpha > sh.Target) sh.Alpha = Math.Max(sh.Target, sh.Alpha - step);
                if (sh.Alpha <= 0f && sh.Target <= 0f) { _drop.Add(kv.Key); continue; }

                WorldLabel l = sh.Label;
                LabelLayout lay = l.Layout;
                if (lay == null) continue;

                float dx = (float)l.X - eyeX, dz = (float)l.Z - eyeZ;
                float y = (l.Y - curvature * (dx * dx + dz * dz) * (0.5f / EarthRadius)) * exaggeration;
                float cx = (float)l.X * vp[0] + y * vp[4] + (float)l.Z * vp[8] + vp[12];
                float cy = (float)l.X * vp[1] + y * vp[5] + (float)l.Z * vp[9] + vp[13];
                float cw = (float)l.X * vp[3] + y * vp[7] + (float)l.Z * vp[11] + vp[15];
                if (cw <= 0.0001f) continue;
                float sx = (cx / cw * 0.5f + 0.5f) * width, sy = (0.5f - cy / cw * 0.5f) * height;

                float left = (float)Math.Round(sx + lay.BoxOffX), top = (float)Math.Round(sy + lay.BoxOffY);
                if (left > width || top > height || left + lay.W < 0 || top + lay.H < 0) continue;

                if (lay.AtlasGen != Atlas.Generation) lay.Resolve(Atlas, l.FaceName);

                float a = sh.Alpha;
                float fr = ((l.Fill >> 16) & 255) / 255f, fg = ((l.Fill >> 8) & 255) / 255f, fb = (l.Fill & 255) / 255f, fa = ((l.Fill >> 24) & 255) / 255f * a;
                uint hc = l.HaloFill.HasValue ? l.HaloFill.Value : 0u;
                float hr = ((hc >> 16) & 255) / 255f, hg = ((hc >> 8) & 255) / 255f, hb = (hc & 255) / 255f;
                float ha = l.HaloFill.HasValue ? ((hc >> 24) & 255) / 255f * a : 0f;

                GlyphRef[] gl = lay.Glyphs;
                for (int g = 0; g < gl.Length && quads < buildMax; g++)
                {
                    GlyphInfo info = lay.Infos[g];
                    if (info == null || info.W <= 0) continue;
                    float x0 = left + gl[g].PenX + info.OffX, y0 = top + gl[g].Baseline + info.OffY;
                    float x1 = x0 + info.W, y1 = y0 + info.H;
                    int v = quads * 4 * FloatsPerVertex;
                    Put(verts, v, x0, y0, info.U0, info.V0, fr, fg, fb, fa, hr, hg, hb, ha);
                    Put(verts, v + FloatsPerVertex, x1, y0, info.U1, info.V0, fr, fg, fb, fa, hr, hg, hb, ha);
                    Put(verts, v + 2 * FloatsPerVertex, x1, y1, info.U1, info.V1, fr, fg, fb, fa, hr, hg, hb, ha);
                    Put(verts, v + 3 * FloatsPerVertex, x0, y1, info.U0, info.V1, fr, fg, fb, fa, hr, hg, hb, ha);
                    quads++;
                }
            }
            foreach (ulong id in _drop) _shown.Remove(id);
            StatShown = _shown.Count;
            if (LinesEnabled || _shownLines.Count > 0)
                quads = AppendLineQuads(vp, eyeX, eyeZ, exaggeration, curvature, width, height, step, verts, quads, buildMax);

            // A glyph's outline must never cover its neighbour's fill (tight letters on curved road names lost
            // half a letter that way). Same as the 2D map: every halo first, then every fill on top.
            int n4 = quads * 4 * FloatsPerVertex;
            Array.Copy(verts, 0, verts, n4, n4);
            for (int v = 0; v < quads * 4; v++)
            {
                verts[v * FloatsPerVertex + 7] = 0f;                    // first copy: halo only
                verts[n4 + v * FloatsPerVertex + 11] = 0f;              // second copy: fill only
            }
            return quads * 2;
        }

        private static void Put(float[] v, int o, float x, float y, float u, float t,
                                float fr, float fg, float fb, float fa, float hr, float hg, float hb, float ha)
        {
            v[o] = x; v[o + 1] = y; v[o + 2] = u; v[o + 3] = t;
            v[o + 4] = fr; v[o + 5] = fg; v[o + 6] = fb; v[o + 7] = fa;
            v[o + 8] = hr; v[o + 9] = hg; v[o + 10] = hb; v[o + 11] = ha;
        }

        /// <summary>True while something is still fading, so the page does not idle-throttle mid-fade.</summary>
        public bool Fading
        {
            get
            {
                foreach (var kv in _shown) if (kv.Value.Alpha != kv.Value.Target) return true;
                return LinesFading;
            }
        }
    }
}
