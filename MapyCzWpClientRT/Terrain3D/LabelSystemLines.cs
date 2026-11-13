using System;
using System.Collections.Generic;
using System.Diagnostics;
using Br4Decoder;
using MapRender.Label;
using MapRender.Raster;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>One road/trail name fragment from a map tile: the polyline in world metres (local space),
    /// plus the style's text settings. Pixel units ("tile px") are the map tile's own, as in the 2D engine.</summary>
    internal sealed class WorldLine
    {
        public string Text, FaceName;
        public float Size, HaloRadius, Margin, MaxCharAngle, RepeatDistance, PerpOffset;
        public uint Fill;
        public uint? HaloFill;
        public int DrawOrder, Zoom;
        public double[] X, Z;
        public double Mpp;              // world metres per tile pixel
        public int TileSize;            // map tile pixels per tile side
        public System.Collections.Generic.List<MapRender.Raster.Vec2> Px;   // fragment polyline, global tile px at Zoom (as the 2D map has it)
        public int[] PartStarts;        // chain: where each joined fragment starts (vertex index)
        public double[] CumPx;          // arc length in tile px, built on the worker
    }

    /// <summary>One instance of a line label: where along its fragment the text sits (tile px).</summary>
    internal sealed class LineInst
    {
        public WorldLine L;
        public ulong Id;
        public double StartArc, TextLen;
        public double AnchorX, AnchorZ;
        public float AnchorY;           // ground height at the anchor, refreshed every few passes
        public int HeightPass;
        public char[] Chars;
        public float[] Pen, Adv;        // per glyph, tile px at the label's own size
    }

    /// <summary>A line label that won placement: every glyph's four corners in the world (flat on the ground,
    /// following the slope), already oriented for reading. The UI thread projects them every frame.</summary>
    internal sealed class PlacedLine
    {
        public ulong Id;
        public int DrawOrder;
        public uint Fill;
        public uint? HaloFill;
        public string Face, Text;
        public float R;                 // glyph raster size in the atlas (screen px)
        public int HaloPx;
        public char[] Chars;
        public float[] Corners;         // per glyph 4 corners x (x, y, z): top-left, top-right, bottom-right, bottom-left
        public GlyphInfo[] Infos;
        public int AtlasGen = -1;
        // Kept from the layout until the name has won its place; then the glyph bitmaps are fetched (FinishLine).
        public double[] Frame;          // per glyph: pen x, z, direction x, z, down-normal x, z
        public float[] Slope;           // per glyph: ground height, slope along, slope across
        public float[] Adv;
        public float Ratio, BaselineDown, PerpOff;
        public double Mpp;
    }

    /// <summary>
    /// Stage 3C: road and trail names. Same split as the point labels (worker decides, UI re-projects) but the
    /// text lies FLAT on the ground, as on mapy.cz's own 3D map: no billboards, no screen-space layout. Anchors
    /// and repeat spacing are the 2D engine's rules; glyphs follow the polyline in world space, tilt with the
    /// terrain, read left to right on screen, and are dropped when the view foreshortens them too much.
    /// </summary>
    internal sealed partial class LabelSystem
    {
        private const int MaxLineAccepted = 150;
        private const int MaxLineExamined = 2000;
        private const int MaxTileBuildsPerPass = 6;
        private const float MinLineScreenPx = 4f;
        private const float MinLineAspect = 0.22f;
        private static readonly float[] RasterSizes = { 8f, 11f, 15.5f, 21f, 29f, 40f };

        public bool LinesEnabled = true;
        public double StatLinesGatherMs, StatLinesLayoutMs, StatLinesBuildMs, StatPointsMs;
        public int StatLinesBuilt, StatLinesTried, StatLinesDup, StatLinesRejEnd;
        public double StatLinesLayoutOnlyMs, StatLinesCollideMs;
        private readonly Stopwatch _lineSw = new Stopwatch();
        public string PendingSample;
        public int StatLinesCandidates, StatLinesPlaced, StatLinesRejFlat, StatLinesRejBend, StatLinesRejOcc, StatLinesRejCollide;

        private HashSet<ulong> _prevLines = new HashSet<ulong>();
        private int _bentLogBudget;
        private readonly Dictionary<ulong, bool> _lineReversed = new Dictionary<ulong, bool>();
        private readonly Dictionary<ulong, int> _lineOccluded = new Dictionary<ulong, int>();

        private sealed class ShownLine
        {
            public PlacedLine P;
            public float Alpha, Target;
        }
        private readonly Dictionary<ulong, ShownLine> _shownLines = new Dictionary<ulong, ShownLine>();
        private readonly List<ulong> _dropLines = new List<ulong>();
        private PlacementResult _appliedLines;

        // ---- instances (worker) -------------------------------------------------------------
        // Road names are tile fragments (clipped at tile edges). As on the 2D map and in the real engine
        // (CMultipartLine), the fragments of one road at one zoom are joined into chains first; the anchors
        // come per PART (a fragment's own length, stable while other tiles load) and the text may run across
        // parts. Without this, short fragments could not hold their own name and most names were dropped.

        private sealed class ChainSet
        {
            public long Sig;
            public long BuiltMs;
            public List<LineInst> Insts = new List<LineInst>();
        }
        private readonly Dictionary<int, ChainSet> _chains = new Dictionary<int, ChainSet>();
        private readonly Stopwatch _chainClock = Stopwatch.StartNew();
        private const long ChainRebuildMinMs = 600;

        private sealed class TextMetrics
        {
            public char[] Chars;
            public float[] Pen, Adv;
            public double Len;
        }
        private readonly Dictionary<string, TextMetrics> _metrics = new Dictionary<string, TextMetrics>();

        private TextMetrics Metrics(string face, float size, string text)
        {
            string key = (face ?? "") + "|" + size.ToString("0.###") + "|" + text;
            TextMetrics m;
            if (_metrics.TryGetValue(key, out m)) return m;
            var chars = new List<char>(text.Length);
            var pens = new List<float>(text.Length);
            var advs = new List<float>(text.Length);
            float pen = 0;
            char prev = '\0';
            foreach (char ch in text)
            {
                float adv = Atlas.MeasureAdvance(face, size, prev, ch);
                if (!char.IsWhiteSpace(ch)) { chars.Add(ch); pens.Add(pen); advs.Add(adv); }
                pen += adv;
                prev = ch;
            }
            m = new TextMetrics { Chars = chars.ToArray(), Pen = pens.ToArray(), Adv = advs.ToArray(), Len = pen };
            if (_metrics.Count > 4000) _metrics.Clear();
            _metrics[key] = m;
            return m;
        }

        /// <summary>Hash of a fragment's text and vertices (to half a tile pixel), the same for either direction.</summary>
        private static ulong GeometryHash(WorldLine w)
        {
            var pts = w.Px;
            int n = pts.Count;
            ulong fwd = 1469598103934665603UL, rev = 1469598103934665603UL;
            for (int i = 0; i < n; i++)
            {
                MapRender.Raster.Vec2 a = pts[i], b = pts[n - 1 - i];
                fwd = (fwd ^ (ulong)(long)Math.Round(a.X * 2.0)) * 1099511628211UL;
                fwd = (fwd ^ (ulong)(long)Math.Round(a.Y * 2.0)) * 1099511628211UL;
                rev = (rev ^ (ulong)(long)Math.Round(b.X * 2.0)) * 1099511628211UL;
                rev = (rev ^ (ulong)(long)Math.Round(b.Y * 2.0)) * 1099511628211UL;
            }
            ulong h = fwd < rev ? fwd : rev;
            foreach (char ch in w.Text) h = (h ^ ch) * 1099511628211UL;
            return (h ^ (ulong)w.DrawOrder) * 1099511628211UL;
        }

        /// <summary>Joins one zoom's fragments into chains and lays out their anchors.</summary>
        private List<LineInst> BuildChains(int zoom, List<LabelTile> tiles)
        {
            var frags = new List<LabelCandidate>();
            var templates = new Dictionary<string, WorldLine>();
            int tileSize = 0;
            // The map keeps a road's whole data-tile polyline in every display tile it touches, so neighbouring tiles
            // report identical copies. Joining a copy to the original would run the chain there and back (a 180 degree
            // turn: names rejected as too bent, split numbers). Identical copies, in either direction, are dropped.
            var seenGeo = new HashSet<ulong>();
            int copies = 0;
            foreach (LabelTile t in tiles)
            {
                foreach (WorldLine w in t.Lines)
                {
                    tileSize = w.TileSize;
                    if (!seenGeo.Add(GeometryHash(w))) { copies++; continue; }
                    string key = w.DrawOrder + "|" + w.Text;
                    if (!templates.ContainsKey(key)) templates[key] = w;
                    frags.Add(new LabelCandidate { Kind = LabelGeometryKind.Line, Text = w.Text, DrawOrderIndex = w.DrawOrder, Polyline = w.Px });
                }
            }
            StatLinesCopies = copies;
            var insts = new List<LineInst>();
            if (frags.Count == 0 || tileSize <= 0) return insts;

            double ox, oz, ex, ez;
            _field.TileToLocal(zoom, 0, 0, out ox, out oz);
            _field.TileToLocal(zoom, 1, 0, out ex, out ez);
            double mpp = Math.Sqrt((ex - ox) * (ex - ox) + (ez - oz) * (ez - oz)) / tileSize;

            foreach (LabelCandidate chain in LineAssembler.Assemble(frags))
            {
                WorldLine t;
                if (!templates.TryGetValue(chain.DrawOrderIndex + "|" + chain.Text, out t)) continue;
                int n = chain.Polyline.Count;
                if (n < 2) continue;
                var xs = new double[n];
                var zs = new double[n];
                for (int i = 0; i < n; i++)
                    _field.TileToLocal(zoom, chain.Polyline[i].X / (double)tileSize, chain.Polyline[i].Y / (double)tileSize, out xs[i], out zs[i]);
                // Vertex noise (tile-precision zigzags a pixel or two wide) turns neighbouring glyphs sharply
                // against each other and fails the bend test on roads that read as straight: drop vertices that
                // deviate less than 0.8 tile px from the line, keeping the part boundaries.
                int[] partStarts = chain.PartVertexStarts;
                Simplify(ref xs, ref zs, ref partStarts, 0.8 * mpp);
                var l = new WorldLine
                {
                    Text = t.Text, FaceName = t.FaceName, Size = t.Size, Fill = t.Fill, HaloFill = t.HaloFill, HaloRadius = t.HaloRadius,
                    Margin = t.Margin, MaxCharAngle = t.MaxCharAngle, RepeatDistance = t.RepeatDistance, PerpOffset = t.PerpOffset,
                    DrawOrder = t.DrawOrder, Zoom = zoom, X = xs, Z = zs, Mpp = mpp, TileSize = tileSize, PartStarts = partStarts,
                };
                AddInsts(l, insts);
            }
            return insts;
        }

        /// <summary>Douglas-Peucker; the first/last vertex and every part start are always kept.</summary>
        private static void Simplify(ref double[] xs, ref double[] zs, ref int[] parts, double eps)
        {
            int n = xs.Length;
            if (n < 3) return;
            var keep = new bool[n];
            keep[0] = keep[n - 1] = true;
            if (parts != null) foreach (int p in parts) if (p >= 0 && p < n) keep[p] = true;
            var stack = new Stack<int[]>();
            int prev = 0;
            for (int i = 1; i < n; i++)
                if (keep[i]) { if (i - prev > 1) stack.Push(new[] { prev, i }); prev = i; }
            while (stack.Count > 0)
            {
                int[] seg = stack.Pop();
                int a = seg[0], b = seg[1];
                double ax = xs[a], az = zs[a], dx = xs[b] - ax, dz = zs[b] - az;
                double len2 = dx * dx + dz * dz;
                double best = -1; int bi = -1;
                for (int i = a + 1; i < b; i++)
                {
                    double px = xs[i] - ax, pz = zs[i] - az, dist;
                    if (len2 < 1e-12) dist = Math.Sqrt(px * px + pz * pz);
                    else
                    {
                        double t = Math.Max(0.0, Math.Min(1.0, (px * dx + pz * dz) / len2));
                        double qx = px - dx * t, qz = pz - dz * t;
                        dist = Math.Sqrt(qx * qx + qz * qz);
                    }
                    if (dist > best) { best = dist; bi = i; }
                }
                if (best > eps && bi > 0)
                {
                    keep[bi] = true;
                    if (bi - a > 1) stack.Push(new[] { a, bi });
                    if (b - bi > 1) stack.Push(new[] { bi, b });
                }
            }
            int count = 0;
            var map = new int[n];
            for (int i = 0; i < n; i++) { map[i] = count; if (keep[i]) count++; }
            if (count == n) return;
            var nx = new double[count];
            var nz = new double[count];
            for (int i = 0, k = 0; i < n; i++) if (keep[i]) { nx[k] = xs[i]; nz[k] = zs[i]; k++; }
            if (parts != null)
            {
                var np = new int[parts.Length];
                for (int i = 0; i < parts.Length; i++) np[i] = map[Math.Max(0, Math.Min(n - 1, parts[i]))];
                parts = np;
            }
            xs = nx; zs = nz;
        }

        private void AddInsts(WorldLine l, List<LineInst> list)
        {
            int n = l.X.Length;
            var cum = new double[n];
            for (int i = 1; i < n; i++)
            {
                double dx = l.X[i] - l.X[i - 1], dz = l.Z[i] - l.Z[i - 1];
                cum[i] = cum[i - 1] + Math.Sqrt(dx * dx + dz * dz) / l.Mpp;
            }
            l.CumPx = cum;
            double total = cum[n - 1];

            TextMetrics m = Metrics(l.FaceName, l.Size, l.Text);
            double textLen = m.Len;
            if (m.Chars.Length == 0 || !(textLen > 0) || textLen > total) return;

            foreach (double anchorArc in ComputeAnchorArcs(l, cum, total, textLen))
            {
                double startArc = anchorArc - textLen / 2.0;
                if (startArc < 0) startArc = 0;
                if (startArc + textLen > total) startArc = total - textLen;
                if (startArc < 0) continue;

                double ax, az, tx, tz;
                PointAt(l, startArc + textLen / 2.0, out ax, out az, out tx, out tz);
                ulong id = 1469598103934665603UL;
                foreach (char ch in l.Text) id = (id ^ ch) * 1099511628211UL;
                id = (id ^ (ulong)(long)Math.Round(ax / 6.0)) * 1099511628211UL;
                id = (id ^ (ulong)(long)Math.Round(az / 6.0)) * 1099511628211UL;
                id = (id ^ 0x5bd1e995UL) * 1099511628211UL;

                list.Add(new LineInst
                {
                    L = l, Id = id, StartArc = startArc, TextLen = textLen, AnchorX = ax, AnchorZ = az,
                    AnchorY = _heights.HeightAt(ax, az) + 1f, HeightPass = Passes,
                    Chars = m.Chars, Pen = m.Pen, Adv = m.Adv,
                });
            }
        }

        /// <summary>The 2D engine's / real engine's repeat-anchor rule (CLineAnchorStorage::GenerateRepeatAnchors):
        /// per PART of the chain, from that part's own length; a lone anchor is centred on the whole chain.</summary>
        private static List<double> ComputeAnchorArcs(WorldLine l, double[] cum, double total, double textLen)
        {
            var anchors = new List<double>();
            if (l.RepeatDistance <= 0) { anchors.Add(total * 0.5); return anchors; }

            int effectiveZoom = l.Zoom + 2;
            int referenceZoom = effectiveZoom >= 20 ? 20 : (effectiveZoom + 3) / 4 * 4;
            double step = Math.Max((textLen + l.RepeatDistance) * Math.Pow(2.0, effectiveZoom - referenceZoom), textLen);
            if (!(step > 0) || double.IsInfinity(step)) return anchors;

            int[] parts = l.PartStarts;
            int partCount = parts != null && parts.Length > 0 ? parts.Length : 1;
            for (int p = 0; p < partCount; p++)
            {
                int first = parts != null && parts.Length > 0 ? parts[p] : 0;
                int last = (parts != null && p + 1 < parts.Length) ? parts[p + 1] : cum.Length - 1;
                if (first < 0 || last >= cum.Length || last <= first) continue;
                double partStart = cum[first], partLen = cum[last] - partStart;
                if (!(partLen > 0) || partLen < step * 0.5) continue;
                int count = (int)Math.Round(partLen / step, MidpointRounding.AwayFromZero);
                if (count < 1) continue;
                if (count > 8) count = 8;
                for (int i = 0; i < count; i++)
                    anchors.Add(partStart + (count == 1 ? partLen * 0.5 : (partLen / count) * (i + 0.5)));
            }
            if (anchors.Count == 1) anchors[0] = total * 0.5;
            return anchors;
        }

        private static void PointAt(WorldLine l, double arcPx, out double x, out double z, out double tx, out double tz)
        {
            double[] cum = l.CumPx;
            int n = cum.Length;
            int i = 1;
            if (arcPx >= cum[n - 1]) i = n - 1;
            else if (arcPx > 0) { while (i < n - 1 && cum[i] < arcPx) i++; }
            double a0 = cum[i - 1], a1 = cum[i];
            double t = a1 > a0 ? (arcPx - a0) / (a1 - a0) : 0.0;
            if (t < 0) t = 0; else if (t > 1) t = 1;
            double dx = l.X[i] - l.X[i - 1], dz = l.Z[i] - l.Z[i - 1];
            x = l.X[i - 1] + dx * t;
            z = l.Z[i - 1] + dz * t;
            double len = Math.Sqrt(dx * dx + dz * dz);
            if (len < 1e-9) { tx = 1; tz = 0; } else { tx = dx / len; tz = dz / len; }
        }

        private static float QuantizeRaster(float r)
        {
            float best = RasterSizes[0], bestD = float.MaxValue;
            foreach (float c in RasterSizes)
            {
                float d = Math.Abs((float)Math.Log(r / c));
                if (d < bestD) { bestD = d; best = c; }
            }
            return best;
        }

        // ---- placement (worker) ---------------------------------------------------------------

        private struct LineCand
        {
            public LineInst I;
            public float Sx, Sy, Dist;
            public bool Incumbent;
        }

        /// <summary>Collects every road-name instance that may be shown, best first (on screen last pass, then the
        /// style's draw order, then nearest). No layout yet: that happens in <see cref="TryLine"/>.</summary>
        private List<LineCand> GatherLines(LabelSnapshot s, List<LabelTile> tiles)
        {
            StatLinesBuilt = 0; StatLinesBuildMs = 0;
            var clock = Stopwatch.StartNew();

            // Which tiles have a finer tile in use somewhere inside them: only names there need the per-name
            // "a finer tile owns this spot" check.
            var hasFiner = new HashSet<long>();
            foreach (long k in s.InUse)
            {
                int kz = (int)(k >> 48), kx = (int)((k >> 24) & 0xFFFFFF), ky = (int)(k & 0xFFFFFF);
                for (int zz = kz - 1; zz >= MapTileStreamer.MinZoom; zz--)
                {
                    int d = kz - zz;
                    if (!hasFiner.Add(MapTileStreamer.Key(zz, kx >> d, ky >> d))) break;
                }
            }

            // Fragments grouped by zoom; each zoom's chains are rebuilt when its tile set changed (at most every
            // ChainRebuildMinMs, so panning does not re-join everything on every pass).
            var byZoom = new Dictionary<int, List<LabelTile>>();
            var sigs = new Dictionary<int, long>();
            foreach (LabelTile tile in tiles)
            {
                if (tile.Lines == null || tile.Lines.Length == 0) continue;
                List<LabelTile> list;
                if (!byZoom.TryGetValue(tile.Z, out list)) { list = new List<LabelTile>(); byZoom[tile.Z] = list; sigs[tile.Z] = 0; }
                list.Add(tile);
                long key = MapTileStreamer.Key(tile.Z, tile.X, tile.Y);
                sigs[tile.Z] = sigs[tile.Z] + (long)((ulong)key * 0x9E3779B97F4A7C15UL);
            }
            var drop = new List<int>();
            foreach (var kv in _chains) if (!byZoom.ContainsKey(kv.Key)) drop.Add(kv.Key);
            foreach (int z in drop) _chains.Remove(z);

            var buildClock = new Stopwatch();
            long now = _chainClock.ElapsedMilliseconds;
            foreach (var kv in byZoom)
            {
                ChainSet set;
                long sig = sigs[kv.Key] + kv.Value.Count;
                bool have = _chains.TryGetValue(kv.Key, out set);
                if (have && (set.Sig == sig || now - set.BuiltMs < ChainRebuildMinMs)) continue;
                buildClock.Start();
                var fresh = new ChainSet { Sig = sig, BuiltMs = now, Insts = BuildChains(kv.Key, kv.Value) };
                buildClock.Stop();
                _chains[kv.Key] = fresh;
                StatLinesBuilt++;
            }
            StatLinesBuildMs = buildClock.Elapsed.TotalMilliseconds;

            var cands = new List<LineCand>();
            foreach (var kv in _chains)
            {
                int tz = kv.Key;
                foreach (LineInst inst in kv.Value.Insts)
                {
                    if (_gatherSkipDecided && (_decLines.ContainsKey(inst.Id) || _epLines.ContainsKey(inst.Id))) continue;
                    // The anchor's own tile at this zoom must be in use, and no finer tile may own the spot.
                    double tx0, ty0;
                    _field.LocalToTile(tz, inst.AnchorX, inst.AnchorZ, out tx0, out ty0);
                    long own = MapTileStreamer.Key(tz, (int)Math.Floor(tx0), (int)Math.Floor(ty0));
                    if (!s.InUse.Contains(own)) continue;
                    if (hasFiner.Contains(own))
                    {
                        bool finer = false;
                        for (int zf = tz + 1; zf <= MapTileStreamer.MaxZoom && !finer; zf++)
                        {
                            double tx, ty;
                            _field.LocalToTile(zf, inst.AnchorX, inst.AnchorZ, out tx, out ty);
                            if (s.InUse.Contains(MapTileStreamer.Key(zf, (int)Math.Floor(tx), (int)Math.Floor(ty)))) finer = true;
                        }
                        if (finer) continue;
                    }
                    if (Passes - inst.HeightPass > 16) { inst.AnchorY = _heights.HeightAt(inst.AnchorX, inst.AnchorZ) + 1f; inst.HeightPass = Passes; }

                    float sx, sy, cw;
                    if (!Project(s.ViewProj, (float)inst.AnchorX, (inst.AnchorY - Drop(s, (float)inst.AnchorX, (float)inst.AnchorZ)) * s.Exaggeration,
                                 (float)inst.AnchorZ, s.Width, s.Height, out sx, out sy, out cw)) continue;
                    if (sx < -0.2f * s.Width || sx > 1.2f * s.Width || sy < -0.2f * s.Height || sy > 1.2f * s.Height) continue;
                    cands.Add(new LineCand { I = inst, Sx = sx, Sy = sy, Dist = cw, Incumbent = _prevLines.Contains(inst.Id) });
                }
            }
            StatLinesCandidates = cands.Count;

            cands.Sort((a, b) =>
            {
                if (a.Incumbent != b.Incumbent) return a.Incumbent ? -1 : 1;
                int c = a.I.L.DrawOrder.CompareTo(b.I.L.DrawOrder);
                if (c != 0) return c;
                c = a.Dist.CompareTo(b.Dist);
                return c != 0 ? c : a.I.Id.CompareTo(b.I.Id);
            });
            StatLinesGatherMs = clock.Elapsed.TotalMilliseconds;
            return cands;
        }

        /// <summary>Per-pass state of the road-name placement, shared by the calls of <see cref="TryLine"/>.</summary>
        private sealed class LinePassState
        {
            public readonly HashSet<ulong> NewPrev = new HashSet<ulong>();
            public readonly HashSet<ulong> Seen = new HashSet<ulong>();
            public readonly Dictionary<string, List<double[]>> KeptByText = new Dictionary<string, List<double[]>>();
            public int Examined;
            public bool LoggedSample;
            public string Sample;
            public float OffX, OffY;                    // 2D pan offset: collision space = screen - offset
            public readonly List<EpochLine> Added = new List<EpochLine>();
        }

        /// <summary>Lays out one candidate and tries to place it. Duplicates and "too flat" rejects are cheap and
        /// do not count against the per-pass budget (st.Examined).</summary>
        private bool TryLine(LabelSnapshot s, LineCand c, PlacementResult result, LinePassState st)
        {
            StatLinesTried++;
            if (!st.Seen.Add(c.I.Id)) { StatLinesDup++; return false; }
            WorldLine l = c.I.L;

            // Same road reported by neighbouring tiles / zoom levels: keep the first (best-ranked) of any
            // same-text instances whose anchors are closer than one text length.
            List<double[]> kept;
            double minSep = c.I.TextLen * l.Mpp * 0.9;
            if (st.KeptByText.TryGetValue(l.Text, out kept))
            {
                foreach (double[] k in kept)
                {
                    double dx = k[0] - c.I.AnchorX, dz = k[1] - c.I.AnchorZ;
                    if (dx * dx + dz * dz < minSep * minSep) { StatLinesDup++; return false; }
                }
            }

            int reject;
            CollisionQuad[] boxes;
            _lineSw.Restart();
            PlacedLine placed = LayoutLine(s, c.I, out boxes, out reject);
            StatLinesLayoutOnlyMs += _lineSw.Elapsed.TotalMilliseconds;
            if (reject != 1) st.Examined++;                 // cheap "too flat / off screen" rejects do not use up the budget
            if (placed == null)
            {
                if (reject == 1) StatLinesRejFlat++; else if (reject == 2) StatLinesRejBend++; else if (reject == 3) StatLinesRejOcc++; else if (reject == 4) StatLinesRejEnd++;
                return reject != 1;         // "off screen / too foreshortened" is not a decision: it is tried again when the view changes
            }

            boxes = ToCollisionSpace(boxes, st);

            // POI icons and peak signs: slide along the road (right first, then left, up to MaxSlideSteps characters
            // each way) to the first position that clears them, as the real engine does for line markers. If none
            // does, the name stays where it was and takes its chances in the normal collision test.
            if (_markerCount > 0 && OverlapsMarkers(boxes))
            {
                double step = c.I.TextLen / Math.Max(1, c.I.Chars.Length);
                double total = l.CumPx[l.CumPx.Length - 1];
                bool slid = false;
                for (int k = 1; k <= MaxSlideSteps && !slid; k++)
                {
                    for (int dir = 0; dir < 2 && !slid; dir++)
                    {
                        double start = c.I.StartArc + (dir == 0 ? 1 : -1) * k * step;
                        if (start < 0 || start + c.I.TextLen > total) continue;
                        LineInst alt = Shifted(c.I, start);
                        CollisionQuad[] b2;
                        int r2;
                        _lineSw.Restart();
                        PlacedLine p2 = LayoutLine(s, alt, out b2, out r2);
                        StatLinesLayoutOnlyMs += _lineSw.Elapsed.TotalMilliseconds;
                        if (p2 == null) continue;
                        b2 = ToCollisionSpace(b2, st);
                        if (OverlapsMarkers(b2)) continue;
                        c.I = alt; placed = p2; boxes = b2; slid = true;
                        StatLinesSlid++;
                    }
                }
            }
            float repeat = l.RepeatDistance > 0 ? l.RepeatDistance * 2f : 0f;
            var collidable = new Collidable
            {
                Boxes = boxes,
                Margin = (l.Margin > 0 ? l.Margin : CollisionIndex.DefaultMargin) + (c.Incumbent ? 0f : 4f),
                StaticOrder = CollisionIndex.PackStaticOrder(0, (uint)Math.Max(0, l.DrawOrder), (uint)(c.I.Id & 0x7FFFFFFFUL)),
                Layer = 0, CanCollideWith = ~0,
                RepeatTextHash = Fnv1a64.Hash(l.Text),
                MinRepeatDistance = repeat,
            };
            _lineSw.Restart();
            bool ok = _collision.TryPlace(collidable);
            StatLinesCollideMs += _lineSw.Elapsed.TotalMilliseconds;
            if (!ok) { StatLinesRejCollide++; return true; }
            _lineSw.Restart();
            FinishLine(placed);
            StatLinesLayoutOnlyMs += _lineSw.Elapsed.TotalMilliseconds;

            if (kept == null) { kept = new List<double[]>(); st.KeptByText[l.Text] = kept; }
            kept.Add(new[] { c.I.AnchorX, c.I.AnchorZ });
            result.Lines.Add(placed);
            st.NewPrev.Add(c.I.Id);
            st.Added.Add(new EpochLine { P = placed, Col = collidable, I = c.I, RefX = c.Sx - st.OffX, RefY = c.Sy - st.OffY });

            // Diagnostics (every 8th pass, one name): glyph spacing, to check advances against glyph widths.
            if (!st.LoggedSample && Passes % 8 == 1 && placed.Chars.Length >= 3)
            {
                st.LoggedSample = true;
                var sb = new System.Text.StringBuilder();
                sb.Append("line sample '").Append(l.Text).Append("' size ").Append(l.Size.ToString("0.0")).Append(" R ").Append(placed.R)
                  .Append(" halo ").Append(placed.HaloPx).Append(" codes");
                foreach (char ch in l.Text) sb.Append(' ').Append(((int)ch).ToString("X4"));
                sb.Append(" | glyph pen/adv/w/offx (tile px):");
                float ratio = l.Size / placed.R;
                for (int g = 0; g < Math.Min(4, placed.Chars.Length); g++)
                {
                    GlyphInfo gi = placed.Infos[g];
                    sb.Append(' ').Append(placed.Chars[g]).Append('=').Append(c.I.Pen[g].ToString("0.0")).Append('/').Append(c.I.Adv[g].ToString("0.0"));
                    if (gi != null) sb.Append('/').Append((gi.W * ratio).ToString("0.0")).Append('/').Append((gi.OffX * ratio).ToString("0.0"));
                }
                st.Sample = sb.ToString();      // logged after the pass, outside the timed loop
            }
            return true;
        }

        private const int MaxSlideSteps = 6;

        /// <summary>Unit direction from the pen (on segment si, e metres in) to the line point <paramref name="dist"/> metres
        /// further along the polyline; the segment direction (sdx, sdz) when that is degenerate.</summary>
        private static void ChordDir(double[] rx, double[] rz, int nv, int si, double e, double dist, double sdx, double sdz, out double cdx, out double cdz)
        {
            double px = rx[si] + sdx * e, pz = rz[si] + sdz * e;
            double ex = px, ez = pz, remaining = dist, off = e;
            int j = si;
            while (j < nv - 1)
            {
                double jx = rx[j + 1] - rx[j], jz = rz[j + 1] - rz[j];
                double jl = Math.Sqrt(jx * jx + jz * jz);
                double avail = jl - off;
                if (jl > 1e-9 && remaining <= avail)
                {
                    double t = (off + remaining) / jl;
                    ex = rx[j] + jx * t; ez = rz[j] + jz * t;
                    remaining = 0;
                    break;
                }
                if (jl > 1e-9) remaining -= Math.Max(0.0, avail);
                ex = rx[j + 1]; ez = rz[j + 1];
                j++; off = 0;
            }
            double vx = ex - px, vz = ez - pz, vl = Math.Sqrt(vx * vx + vz * vz);
            if (vl < 1e-9) { cdx = sdx; cdz = sdz; }
            else { cdx = vx / vl; cdz = vz / vl; }
        }
        public int StatLinesSlid, StatLinesCopies;

        private static CollisionQuad[] ToCollisionSpace(CollisionQuad[] boxes, LinePassState st)
        {
            if (st.OffX == 0f && st.OffY == 0f) return boxes;
            var shifted = new CollisionQuad[boxes.Length];
            var o = new Vec2(st.OffX, st.OffY);
            for (int b = 0; b < boxes.Length; b++)
                shifted[b] = new CollisionQuad(boxes[b].C0 - o, boxes[b].C1 - o, boxes[b].C2 - o, boxes[b].C3 - o);
            return shifted;
        }

        private bool OverlapsMarkers(CollisionQuad[] boxes)
        {
            return _markers.Overlaps(new Collidable { Boxes = boxes, Margin = 2f, StaticOrder = 0, Layer = 0, CanCollideWith = ~0 });
        }

        /// <summary>The same instance, the text moved to start at another arc position.</summary>
        private LineInst Shifted(LineInst i, double startArc)
        {
            double ax, az, tx, tz;
            PointAt(i.L, startArc + i.TextLen / 2.0, out ax, out az, out tx, out tz);
            return new LineInst
            {
                L = i.L, Id = i.Id, StartArc = startArc, TextLen = i.TextLen, AnchorX = ax, AnchorZ = az,
                AnchorY = _heights.HeightAt(ax, az) + 1f, HeightPass = Passes, Chars = i.Chars, Pen = i.Pen, Adv = i.Adv,
            };
        }

        private bool ProjectW(LabelSnapshot s, float x, float y, float z, out float sx, out float sy)
        {
            float cw;
            return Project(s.ViewProj, x, (y - Drop(s, x, z)) * s.Exaggeration, z, s.Width, s.Height, out sx, out sy, out cw);
        }

        private const int HeightSamples = 5;

        /// <summary>Lays one instance out on the ground. reject: 1 too foreshortened / off screen, 2 too bent, 3 hidden.
        /// Heights: looking straight down they do not move anything on screen, so the anchor height is used for
        /// all of it; in 3D five samples along the text plus one to the side, interpolated per glyph (height
        /// lookups were most of the cost: ~100 per name before).</summary>
        private PlacedLine LayoutLine(LabelSnapshot s, LineInst inst, out CollisionQuad[] boxes, out int reject)
        {
            boxes = null; reject = 0;
            WorldLine l = inst.L;
            double s0 = inst.StartArc, len = inst.TextLen, endArc = s0 + len;
            bool flat = s.Ortho;

            // Height samples along the text, in arc order (not reading order).
            var hs = new float[HeightSamples];
            double seg = len / (HeightSamples - 1);
            double jx, jz, jtx, jtz;
            for (int k = 0; k < HeightSamples; k++)
            {
                if (flat) { hs[k] = inst.AnchorY - 1f; continue; }
                double px, pz;
                PointAt(l, s0 + seg * k, out px, out pz, out jtx, out jtz);
                hs[k] = _heights.HeightAt(px, pz);
            }

            double ax, az, bx, bz, mx, mz, tx, tz;
            PointAt(l, s0, out ax, out az, out jx, out jz);
            PointAt(l, endArc, out bx, out bz, out jx, out jz);
            PointAt(l, s0 + len / 2.0, out mx, out mz, out tx, out tz);
            float ay = hs[0] + 1f, by = hs[HeightSamples - 1] + 1f, my = hs[HeightSamples / 2] + 1f;

            float asx, asy, bsx, bsy, msx, msy;
            if (!ProjectW(s, (float)ax, ay, (float)az, out asx, out asy) ||
                !ProjectW(s, (float)bx, by, (float)bz, out bsx, out bsy) ||
                !ProjectW(s, (float)mx, my, (float)mz, out msx, out msy)) { reject = 1; return null; }

            // Reading direction: left to right on screen, with hysteresis so a road running straight up the
            // screen does not flip back and forth.
            float dxs = bsx - asx;
            bool reversed;
            if (_lineReversed.TryGetValue(inst.Id, out reversed))
            {
                if (reversed && dxs > 6f) reversed = false;
                else if (!reversed && dxs < -6f) reversed = true;
            }
            else reversed = dxs < 0f;
            _lineReversed[inst.Id] = reversed;

            // Local frame at the middle, in reading direction; the "down" side of the text is the normal
            // that points down the screen.
            double rtx = reversed ? -tx : tx, rtz = reversed ? -tz : tz;
            double nx0 = -rtz, nz0 = rtx;
            double L = l.Size * l.Mpp;
            float py = my, qy = my;
            if (!flat)
            {
                py = _heights.HeightAt(mx + rtx * L, mz + rtz * L) + 1f;
                qy = _heights.HeightAt(mx + nx0 * L, mz + nz0 * L) + 1f;
            }
            float psx, psy, qsx, qsy;
            if (!ProjectW(s, (float)(mx + rtx * L), py, (float)(mz + rtz * L), out psx, out psy) ||
                !ProjectW(s, (float)(mx + nx0 * L), qy, (float)(mz + nz0 * L), out qsx, out qsy)) { reject = 1; return null; }
            float ux = psx - msx, uy = psy - msy, vx = qsx - msx, vy = qsy - msy;
            float nSign = (vx * -uy + vy * ux) >= 0f ? 1f : -1f;
            float sa = (float)Math.Sqrt(ux * ux + uy * uy) / l.Size, sp = (float)Math.Sqrt(vx * vx + vy * vy) / l.Size;
            float smin = Math.Min(sa, sp), smax = Math.Max(sa, sp);
            if (smax <= 0f || l.Size * smin < MinLineScreenPx || smin / smax < MinLineAspect) { reject = 1; return null; }

            float R = QuantizeRaster(Math.Max(6f, Math.Min(44f, l.Size * smax)));
            float ratio = l.Size / R;
            int haloPx = (l.HaloFill.HasValue && l.HaloRadius > 0) ? (int)Math.Max(1, Math.Min(3, Math.Ceiling(l.HaloRadius * R / l.Size))) : 0;
            // Side slope (metres per metre along the reading-frame normal n0); per glyph it is flipped with nSign.
            float crossSlope = flat ? 0f : (float)((qy - my) / L);

            int gc = inst.Chars.Length;
            var placed = new PlacedLine
            {
                Id = inst.Id, DrawOrder = l.DrawOrder, Fill = l.Fill, HaloFill = l.HaloFill, Face = l.FaceName,
                Text = l.Text, R = R, HaloPx = haloPx, Chars = inst.Chars, Corners = new float[gc * 12], Infos = new GlyphInfo[gc],
                Frame = new double[gc * 6], Slope = new float[gc * 3], Adv = inst.Adv,
                Ratio = ratio, BaselineDown = 0.32f * l.Size, PerpOff = l.PerpOffset, Mpp = l.Mpp,
            };
            var quads = new List<CollisionQuad>(gc);
            float baselineDown = placed.BaselineDown;
            bool anyOnScreen = false;
            const float lift = 1.0f;

            // Glyph placement as in the mapy.cz engine (CTextOnLineGeometryFactory::TryPlaceText with
            // CProjectedPolylineWalker::FindNextPosOnLine): every glyph is a rigid box lying along the polyline
            // SEGMENT its pen is on; the next glyph's pen is where this box's far side projects onto the line
            // (onto the same segment, or the first later segment it reaches). On the inside of a bend the box's
            // top corners push the next glyph further on, so letters never overlap; on the outside they fan out.
            // A turn between consecutive glyphs sharper than max-char-angle-delta rejects the placement.
            // The collision boxes are those glyph BOXES (advance x line height), as in the real engine - no glyph
            // bitmap is needed to decide; bitmaps are fetched only for names that win (FinishLine).
            int nv = l.X.Length;
            double total = l.CumPx[nv - 1];
            var rx = new double[nv];
            var rz = new double[nv];
            var rc = new double[nv];                    // reading-order arc length (tile px)
            for (int k = 0; k < nv; k++)
            {
                int src = reversed ? nv - 1 - k : k;
                rx[k] = l.X[src]; rz[k] = l.Z[src];
                rc[k] = reversed ? total - l.CumPx[src] : l.CumPx[src];
            }
            double mpp = l.Mpp;
            double readStart = reversed ? total - endArc : s0;
            int si = 0;
            while (si < nv - 2 && rc[si + 1] <= readStart) si++;
            double e = (readStart - rc[si]) * mpp;      // pen: metres from the start of segment si
            float vTop = baselineDown - 0.85f * l.Size, vBot = baselineDown + 0.25f * l.Size;      // glyph box, px from the line
            double prevDx = 0, prevDz = 0;
            bool havePrev = false;

            for (int g = 0; g < gc; g++)
            {
                // Current segment (skip degenerate ones).
                double sdx = 0, sdz = 0, slen = 0;
                while (true)
                {
                    sdx = rx[si + 1] - rx[si]; sdz = rz[si + 1] - rz[si];
                    slen = Math.Sqrt(sdx * sdx + sdz * sdz);
                    if (slen > 1e-9 || si >= nv - 2) break;
                    si++; e = 0;
                }
                if (slen <= 1e-9) { reject = 2; return null; }
                double dx = sdx / slen, dz = sdz / slen;
                // The bend test compares each glyph's CHORD (the line from its pen to the line point one glyph box
                // further on), not the single segment under the pen: on a digitised curve the segment directions jump by
                // the full corner angle between two neighbouring glyphs, the chords turn gradually. Placement itself
                // still follows the segments, as in the engine.
                double cdx, cdz;
                ChordDir(rx, rz, nv, si, e, (g < gc - 1 ? inst.Pen[g + 1] - inst.Pen[g] : inst.Adv[g]) * l.Mpp, dx, dz, out cdx, out cdz);
                if (havePrev && l.MaxCharAngle > 0)
                {
                    double dot = Math.Max(-1.0, Math.Min(1.0, cdx * prevDx + cdz * prevDz));
                    double turn = Math.Acos(dot) * 180.0 / Math.PI;
                    if (turn > l.MaxCharAngle)
                    {
                        if (_bentLogBudget > 0)
                        {
                            _bentLogBudget--;
                            _log("bent reject '" + l.Text + "' glyph " + g + "/" + gc + " turn " + turn.ToString("0") + " > " + l.MaxCharAngle.ToString("0") +
                                 " seg " + (slen / mpp).ToString("0.0") + " px, chain " + nv + " vertices, size " + l.Size.ToString("0.0"));
                        }
                        reject = 2; return null;
                    }
                }
                prevDx = cdx; prevDz = cdz; havePrev = true;

                double penX = rx[si] + dx * e, penZ = rz[si] + dz * e;
                double gnx = nSign * -dz, gnz = nSign * dx;
                // Box width to the next glyph's pen (spaces between words included).
                float boxW = g < gc - 1 ? inst.Pen[g + 1] - inst.Pen[g] : inst.Adv[g];

                // Height and slopes at this glyph, from the samples along the text (original arc order).
                double readArc = rc[si] + e / mpp + inst.Adv[g] * 0.5;
                double arcC = (reversed ? total - readArc : readArc) - s0;
                double fk = Math.Max(0.0, Math.Min(HeightSamples - 1.0001, arcC / Math.Max(seg, 1e-9)));
                int k0 = (int)fk;
                float fr = (float)(fk - k0);
                float yc = hs[k0] + (hs[k0 + 1] - hs[k0]) * fr;
                float alongSlope = flat ? 0f : (float)((hs[k0 + 1] - hs[k0]) / Math.Max(seg * mpp, 1e-6));
                float stg = reversed ? -alongSlope : alongSlope;
                float sng = crossSlope * nSign;
                placed.Frame[g * 6] = penX; placed.Frame[g * 6 + 1] = penZ; placed.Frame[g * 6 + 2] = dx; placed.Frame[g * 6 + 3] = dz;
                placed.Frame[g * 6 + 4] = gnx; placed.Frame[g * 6 + 5] = gnz;
                placed.Slope[g * 3] = yc; placed.Slope[g * 3 + 1] = stg; placed.Slope[g * 3 + 2] = sng;

                // The glyph's collision box, projected.
                double cu = boxW * 0.5 * mpp;
                float[] us = { 0f, boxW, boxW, 0f }, vs = { vTop, vTop, vBot, vBot };
                var sc = new Vec2[4];
                for (int c = 0; c < 4; c++)
                {
                    double du = us[c] * mpp, dv = vs[c] * mpp;
                    float wx = (float)(penX + dx * du + gnx * dv), wz = (float)(penZ + dz * du + gnz * dv);
                    float wy = yc + stg * (float)(du - cu) + sng * (float)dv + lift;
                    float sx, sy;
                    if (!ProjectW(s, wx, wy, wz, out sx, out sy)) { reject = 1; return null; }
                    sc[c] = new Vec2(sx, sy);
                    if (sx >= 0 && sx <= s.Width && sy >= 0 && sy <= s.Height) anyOnScreen = true;
                }
                quads.Add(new CollisionQuad(sc[0], sc[1], sc[2], sc[3]));

                if (g == gc - 1) break;
                // Next pen: the far side of this glyph's box projected onto the line.
                double bw = boxW * mpp, bt = vTop * mpp, bb = vBot * mpp;
                double c0x = penX + dx * bw + gnx * bt, c0z = penZ + dz * bw + gnz * bt;
                double c1x = penX + dx * bw + gnx * bb, c1z = penZ + dz * bw + gnz * bb;
                double c2x = penX + gnx * bt, c2z = penZ + gnz * bt;
                double c3x = penX + gnx * bb, c3z = penZ + gnz * bb;
                int j = si;
                bool found = false;
                while (j <= nv - 2)
                {
                    double jdx = rx[j + 1] - rx[j], jdz = rz[j + 1] - rz[j];
                    double jlen = Math.Sqrt(jdx * jdx + jdz * jdz);
                    if (jlen > 1e-9)
                    {
                        jdx /= jlen; jdz /= jlen;
                        double emax = Math.Max(Math.Max((c0x - rx[j]) * jdx + (c0z - rz[j]) * jdz, (c1x - rx[j]) * jdx + (c1z - rz[j]) * jdz),
                                               Math.Max((c2x - rx[j]) * jdx + (c2z - rz[j]) * jdz, (c3x - rx[j]) * jdx + (c3z - rz[j]) * jdz));
                        if (emax <= jlen) { si = j; e = Math.Max(0.0, emax); found = true; break; }
                    }
                    j++;
                }
                if (!found) { reject = 4; return null; }      // ran off the end of the line
            }
            if (quads.Count == 0 || !anyOnScreen) { reject = 1; return null; }

            // Behind a ridge (3D only): the middle hidden for two passes in a row.
            if (!flat && IsOccluded(s, (float)mx, my, (float)mz))
            {
                int n;
                _lineOccluded.TryGetValue(inst.Id, out n);
                _lineOccluded[inst.Id] = ++n;
                if (!(_prevLines.Contains(inst.Id) && n < 2)) { reject = 3; return null; }
            }
            else _lineOccluded.Remove(inst.Id);

            boxes = quads.ToArray();
            return placed;
        }

        /// <summary>Second half of the layout, for a name that WON its place: fetch the glyph bitmaps (rasterised on
        /// first use) and build every glyph's four world corners from the stored frames.</summary>
        private void FinishLine(PlacedLine p)
        {
            int atlasGen = Atlas.Generation;            // BEFORE fetching glyphs: a reset in the middle must make the UI refetch
            double mpp = p.Mpp;
            const float lift = 1.0f;
            for (int g = 0; g < p.Chars.Length; g++)
            {
                GlyphInfo info = Atlas.Get(p.Face, p.R, p.HaloPx, p.Chars[g]);
                p.Infos[g] = info;
                if (info == null || info.W <= 0) continue;
                double penX = p.Frame[g * 6], penZ = p.Frame[g * 6 + 1], dx = p.Frame[g * 6 + 2], dz = p.Frame[g * 6 + 3];
                double gnx = p.Frame[g * 6 + 4], gnz = p.Frame[g * 6 + 5];
                float yc = p.Slope[g * 3], stg = p.Slope[g * 3 + 1], sng = p.Slope[g * 3 + 2];
                float u0 = info.OffX * p.Ratio, u1 = u0 + info.W * p.Ratio;           // pen-relative, tile px
                float v0 = p.BaselineDown + info.OffY * p.Ratio + p.PerpOff, v1 = v0 + info.H * p.Ratio;
                double cu = (u0 + u1) * 0.5 * mpp;
                float[] us = { u0, u1, u1, u0 }, vs = { v0, v0, v1, v1 };
                for (int c = 0; c < 4; c++)
                {
                    double du = us[c] * mpp, dv = vs[c] * mpp;
                    int o = g * 12 + c * 3;
                    p.Corners[o] = (float)(penX + dx * du + gnx * dv);
                    p.Corners[o + 1] = yc + stg * (float)(du - cu) + sng * (float)dv + lift;
                    p.Corners[o + 2] = (float)(penZ + dz * du + gnz * dv);
                }
            }
            p.AtlasGen = atlasGen;
            p.Frame = null; p.Slope = null;
        }

        // ---- per frame (UI thread) --------------------------------------------------------------

        private int AppendLineQuads(float[] vp, float eyeX, float eyeZ, float exaggeration, float curvature, int width, int height,
                                    float fadeStep, float[] verts, int quads, int maxQuads)
        {
            PlacementResult res = _result;
            if (res != _appliedLines)
            {
                _appliedLines = res;
                if (!res.Partial) foreach (var kv in _shownLines) kv.Value.Target = 0;
                foreach (PlacedLine p in res.Lines)
                {
                    ShownLine sh;
                    if (!_shownLines.TryGetValue(p.Id, out sh)) { sh = new ShownLine { Alpha = 0f }; _shownLines[p.Id] = sh; }
                    sh.P = p;
                    sh.Target = 1;
                }
            }

            _dropLines.Clear();
            foreach (var kv in _shownLines)
            {
                ShownLine sh = kv.Value;
                if (sh.Alpha < sh.Target) sh.Alpha = Math.Min(sh.Target, sh.Alpha + fadeStep);
                else if (sh.Alpha > sh.Target) sh.Alpha = Math.Max(sh.Target, sh.Alpha - fadeStep);
                if (sh.Alpha <= 0f && sh.Target <= 0f) { _dropLines.Add(kv.Key); continue; }

                PlacedLine p = sh.P;
                if (p.AtlasGen != Atlas.Generation)
                {
                    for (int g = 0; g < p.Chars.Length; g++) p.Infos[g] = Atlas.Get(p.Face, p.R, p.HaloPx, p.Chars[g]);
                    p.AtlasGen = Atlas.Generation;
                }

                float a = sh.Alpha;
                float fr = ((p.Fill >> 16) & 255) / 255f, fg = ((p.Fill >> 8) & 255) / 255f, fb = (p.Fill & 255) / 255f, fa = ((p.Fill >> 24) & 255) / 255f * a;
                uint hc = p.HaloFill.HasValue ? p.HaloFill.Value : 0u;
                float hr = ((hc >> 16) & 255) / 255f, hg = ((hc >> 8) & 255) / 255f, hb = (hc & 255) / 255f;
                float ha = p.HaloFill.HasValue ? ((hc >> 24) & 255) / 255f * a : 0f;

                for (int g = 0; g < p.Chars.Length && quads < maxQuads; g++)
                {
                    GlyphInfo info = p.Infos[g];
                    if (info == null || info.W <= 0) continue;
                    int v = quads * 4 * FloatsPerVertex;
                    bool ok = true;
                    float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
                    for (int c = 0; c < 4; c++)
                    {
                        int o = g * 12 + c * 3;
                        float wx = p.Corners[o], wy = p.Corners[o + 1], wz = p.Corners[o + 2];
                        float dx = wx - eyeX, dz = wz - eyeZ;
                        float y = (wy - curvature * (dx * dx + dz * dz) * (0.5f / EarthRadius)) * exaggeration;
                        float cx = wx * vp[0] + y * vp[4] + wz * vp[8] + vp[12];
                        float cy = wx * vp[1] + y * vp[5] + wz * vp[9] + vp[13];
                        float cw = wx * vp[3] + y * vp[7] + wz * vp[11] + vp[15];
                        if (cw <= 0.0001f) { ok = false; break; }
                        float sx = (cx / cw * 0.5f + 0.5f) * width, sy = (0.5f - cy / cw * 0.5f) * height;
                        float u = (c == 0 || c == 3) ? info.U0 : info.U1, t = (c < 2) ? info.V0 : info.V1;
                        Put(verts, v + c * FloatsPerVertex, sx, sy, u, t, fr, fg, fb, fa, hr, hg, hb, ha);
                        if (sx < minX) minX = sx; if (sx > maxX) maxX = sx; if (sy < minY) minY = sy; if (sy > maxY) maxY = sy;
                    }
                    if (!ok || maxX < 0 || minX > width || maxY < 0 || minY > height) continue;
                    quads++;
                }
            }
            foreach (ulong id in _dropLines) _shownLines.Remove(id);
            return quads;
        }

        private bool LinesFading
        {
            get
            {
                foreach (var kv in _shownLines) if (kv.Value.Alpha != kv.Value.Target) return true;
                return false;
            }
        }
    }
}
