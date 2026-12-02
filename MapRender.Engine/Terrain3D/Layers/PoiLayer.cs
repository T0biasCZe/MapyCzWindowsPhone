using System;
using System.Collections.Generic;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using MapyCzWpClientRT.Terrain3D.Gpu;

namespace MapyCzWpClientRT.Terrain3D.Layers
{
    /// <summary>
    /// Points of interest as icons standing on the ground. <see cref="PoiStreamer"/> fetches the POIs of the blocks around
    /// the camera target. Each frame: collect the POIs of all finished blocks, group what would overlap, drop what is too
    /// far or off screen, take the nearest first, draw them from one dynamic vertex buffer (one draw per icon texture) and
    /// expose them to tap picking. Icons are depth-TESTED (a ridge hides them) but not depth-written.
    /// The same streamer also delivers the POI lines (cable cars, lifts, metro); they go into the overlay model as the "poi-lines" set,
    /// which the <see cref="PolylineLayer"/> draws.
    /// </summary>
    internal sealed class PoiLayer : RenderLayerBase
    {
        private sealed class PoiIconGpu
        {
            public Texture2D Texture;
            public ShaderResourceView View;
            public int W, H;
        }

        public const string PoiLineSet = "poi-lines";
        private const int MaxPoiQuads = 500;
        private const int PoiCandidateMax = 4000;
        private const float PoiMaxDistance = 15000f;
        private const float PoiDrawScale = 0.8f;

        private readonly GpuContext _gpu;
        private readonly BillboardPipeline _billboards;
        private readonly PickingService _picking;
        private readonly SharpDX.Direct3D11.Buffer _vb;
        private readonly float[] _verts = new float[MaxPoiQuads * 4 * BillboardPipeline.FloatsPerVertex];

        private SceneInfo _scene;
        private PoiStreamer _streamer;
        private readonly Dictionary<long, PoiIconGpu> _icons = new Dictionary<long, PoiIconGpu>();
        private readonly List<List<StreamedPoi>> _cells = new List<List<StreamedPoi>>();
        private readonly StreamedPoi[] _candPoi = new StreamedPoi[PoiCandidateMax];
        private readonly float[] _candKey = new float[PoiCandidateMax];
        private readonly int[] _candIdx = new int[PoiCandidateMax];
        private readonly float[] _candRect = new float[PoiCandidateMax * 4];
        private readonly float[] _takenRects = new float[(MaxPoiQuads + 64) * 4];
        private int _groupZoom = -1, _groupVersion = -1;
        private readonly List<StreamedPoi> _all = new List<StreamedPoi>();
        private readonly Dictionary<long, List<StreamedPoi>> _byIcon = new Dictionary<long, List<StreamedPoi>>();
        private readonly List<long> _groupIcon = new List<long>();
        private readonly List<int> _groupStart = new List<int>(), _groupCount = new List<int>();
        private int _quadCount, _frame;
        private float[] _sortKeys;
        private readonly int[] _sortTmp = new int[PoiCandidateMax];
        private CandidateComparer _comparer;

        private sealed class CandidateComparer : IComparer<int>
        {
            private readonly PoiLayer _layer;
            public CandidateComparer(PoiLayer layer) { _layer = layer; }
            public int Compare(int a, int b) { return _layer._sortKeys[a].CompareTo(_layer._sortKeys[b]); }
        }

        private readonly List<List<StreamedLine>> _lineCells = new List<List<StreamedLine>>();
        private readonly List<StreamedLine> _lineAll = new List<StreamedLine>();
        private int _lineVersion = -1, _lineZoom = -1;
        private bool _linesPublished;

        /// <summary>Where the POI lines go; set by the renderer.</summary>
        public OverlayModel Model;

        public int DrawnCount { get { return _quadCount; } }

        /// <summary>What types arrived from the server (before the filter); survives scene and style changes.</summary>
        public readonly PoiTypeStats TypeStats = new PoiTypeStats();

        private Func<long, bool> _typeFilter;

        /// <summary>Only POIs whose server typeId passes are streamed and drawn (null = all). Changing it restarts the POI blocks (they come back from the disk cache). Render thread.</summary>
        public Func<long, bool> TypeFilter
        {
            get { return _typeFilter; }
            set
            {
                if (_typeFilter == value) return;
                _typeFilter = value;
                if (_scene != null) OnMapReloaded();
            }
        }

        public PoiLayer(GpuContext gpu, BillboardPipeline billboards, PickingService picking)
        {
            _gpu = gpu;
            _billboards = billboards;
            _picking = picking;
            _vb = gpu.CreateDynamicVertexBuffer(MaxPoiQuads * 4 * BillboardPipeline.FloatsPerVertex * sizeof(float));
        }

        public override string Name { get { return "poi"; } }
        public override LayerPass Pass { get { return LayerPass.Billboard; } }
        public override int Order { get { return 0; } }
        public override bool Busy { get { return _streamer != null && _streamer.Pending; } }

        // ---- scene ----

        public override void SetScene(SceneInfo scene)
        {
            _scene = scene;
            if (scene.Tree != null) _streamer = new PoiStreamer(scene.Field, scene.Heights, _typeFilter, TypeStats);
        }

        public override void ReleaseScene()
        {
            if (_streamer != null) { _streamer.Cancel(); _streamer = null; }
            DisposeIcons();
            _quadCount = 0;
            _scene = null;
            ClearLines();
        }

        public override void OnMapReloaded()
        {
            if (_scene == null) return;
            if (_streamer != null) _streamer.Cancel();
            DisposeIcons();
            _picking.ClearDynamic();
            _quadCount = 0; _groupVersion = -1; _groupZoom = -1; _lineVersion = -1; _lineZoom = -1;
            ClearLines();
            _streamer = new PoiStreamer(_scene.Field, _scene.Heights, _typeFilter, TypeStats);
        }

        private void DisposeIcons()
        {
            foreach (var g in _icons.Values) { g.View.Dispose(); g.Texture.Dispose(); }
            _icons.Clear();
        }

        private PoiIconGpu GetIcon(long id, ref int uploads)
        {
            PoiIconGpu g;
            if (_icons.TryGetValue(id, out g)) return g;
            if (uploads >= 3) return null;
            PoiIconPixels px;
            if (!_streamer.TryGetIcon(id, out px)) return null;

            Texture2D texture = _gpu.CreateTextureFromArgb(px.Width, px.Height, px.Pixels);
            g = new PoiIconGpu { Texture = texture, View = new ShaderResourceView(_gpu.Device, texture), W = px.Width, H = px.Height };
            _icons[id] = g;
            uploads++;
            return g;
        }

        // ---- per frame ----

        public override void Update(FrameInfo f)
        {
            // Last frame's streamed POIs leave the pick list; this frame's are added below.
            _picking.ClearDynamic();
            _quadCount = 0;
            _groupIcon.Clear(); _groupStart.Clear(); _groupCount.Clear();
            if (_streamer == null || _scene == null || !Enabled) { ClearLines(); return; }
            _frame++;
            HeightField field = _scene.Field;

            // Blocks (4x4 tiles) at the display zoom, like the 2D map: the server's answer suits that zoom.
            double lat;
            double zoomF = f.Zoom2D(out lat);
            int zd = Math.Max(12, Math.Min(19, (int)Math.Round(zoomF)));
            double tx, ty;
            field.LocalToTile(zd, f.Camera.TargetX, f.Camera.TargetZ, out tx, out ty);
            int bx0 = (int)Math.Floor(tx) >> 2, by0 = (int)Math.Floor(ty) >> 2;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    _streamer.Want(zd, bx0 + dx, by0 + dy, dx * dx + dy * dy);

            // Group what would overlap, once per (zoom, set of finished blocks): icons closer than about their own
            // size are spread around the first of them in the 2D map's square spiral (its same-mark rule), so they
            // sit next to each other instead of hiding one another.
            _cells.Clear();
            _streamer.CopyReady(zd, bx0, by0, _cells);
            int version = _streamer.Version;
            UpdateLines(zd, bx0, by0, version);
            if (zd != _groupZoom || version != _groupVersion)
            {
                _groupZoom = zd; _groupVersion = version;
                Group(zd, lat, f.MapTileSize);
            }

            int uploads = 0, n = 0, rects = 0;
            int statics = _picking.StaticCount;
            for (int i = 0; i < statics && rects < _takenRects.Length / 4; i++)
            {
                float l, t, r, b, w;
                if (f.ScreenRect(_picking.Items[i], out l, out t, out r, out b, out w))
                {
                    _takenRects[rects * 4] = l; _takenRects[rects * 4 + 1] = t; _takenRects[rects * 4 + 2] = r; _takenRects[rects * 4 + 3] = b;
                    rects++;
                }
            }

            // Spiral step: one icon (drawn size) plus a little air.
            for (int k = 0; k < _all.Count && n < PoiCandidateMax; k++)
            {
                StreamedPoi poi = _all[k];
                PoiIconGpu icon = GetIcon(poi.IconId, ref uploads);
                if (icon == null) continue;
                StreamedPoi lead = poi.Lead ?? poi;

                float ddx = (float)lead.X - f.Eye.X, ddy = lead.Y * f.Exaggeration - f.Eye.Y, ddz = (float)lead.Z - f.Eye.Z;
                float dist = (float)Math.Sqrt(ddx * ddx + ddy * ddy + ddz * ddz);
                if (!f.Ortho && dist > PoiMaxDistance) continue;

                TerrainPickable pk = poi.Pick;
                pk.X = (float)lead.X; pk.Z = (float)lead.Z; pk.Y = lead.Y;
                pk.WidthPx = icon.W * PoiDrawScale; pk.HeightPx = icon.H * PoiDrawScale;
                pk.OffXPx = poi.SlotX * (pk.WidthPx + 2f);
                pk.OffYPx = poi.SlotY * (pk.HeightPx * 0.85f + 2f);
                float l, t, r, b, w;
                if (!f.ScreenRect(pk, out l, out t, out r, out b, out w)) continue;
                if (r < 0 || l > f.WidthPx || b < 0 || t > f.HeightPx) continue;

                // Ground height only becomes exact once the finest terrain tile is in: refresh now and then.
                if (_frame - lead.YFrame > 120)
                {
                    lead.Y = _scene.Heights.HeightAt(lead.X, lead.Z) + 6f;
                    lead.YFrame = _frame + (int)(lead.IconId % 60);
                    pk.Y = lead.Y;
                }

                _candPoi[n] = poi; _candKey[n] = dist; _candIdx[n] = n;
                _candRect[n * 4] = l; _candRect[n * 4 + 1] = t; _candRect[n * 4 + 2] = r; _candRect[n * 4 + 3] = b;
                n++;
            }
            if (n == 0) return;

            // Nearest first: sort the index list by distance (this profile's Array.Sort has no
            // keys+items overload with a range, hence the comparer).
            _sortKeys = _candKey;
            Array.Sort(_candIdx, 0, n, _comparer ?? (_comparer = new CandidateComparer(this)));

            // Like the 2D map, icons are not thinned out against each other (only against the summit labels, which
            // are already on screen); crowded ones were grouped and spread above.
            foreach (var kv in _byIcon) kv.Value.Clear();
            int accepted = 0;
            const float pad = 2f;
            for (int s = 0; s < n && accepted < MaxPoiQuads; s++)
            {
                int idx = _candIdx[s];
                float l = _candRect[idx * 4], t = _candRect[idx * 4 + 1], r = _candRect[idx * 4 + 2], b = _candRect[idx * 4 + 3];
                bool overlaps = false;
                for (int o = 0; o < rects; o++)
                {
                    int q = o * 4;
                    if (l < _takenRects[q + 2] + pad && r > _takenRects[q] - pad && t < _takenRects[q + 3] + pad && b > _takenRects[q + 1] - pad) { overlaps = true; break; }
                }
                if (overlaps) continue;

                StreamedPoi poi = _candPoi[idx];
                List<StreamedPoi> group;
                if (!_byIcon.TryGetValue(poi.IconId, out group)) { group = new List<StreamedPoi>(); _byIcon[poi.IconId] = group; }
                group.Add(poi);
                _picking.AddDynamic(poi.Pick);
                accepted++;
            }
            if (accepted == 0) return;

            int quad = 0;
            foreach (var kv in _byIcon)
            {
                if (kv.Value.Count == 0) continue;
                PoiIconGpu g = _icons[kv.Key];
                float halfW = g.W * PoiDrawScale * 0.5f, h = g.H * PoiDrawScale;
                int start = quad;
                foreach (StreamedPoi poi in kv.Value)
                {
                    StreamedPoi lead = poi.Lead ?? poi;
                    float ox = poi.Pick.OffXPx, oy = -poi.Pick.OffYPx;          // corner y is up, the pickable's offset is down
                    int v = quad * 4 * BillboardPipeline.FloatsPerVertex;
                    float[,] corner = { { -halfW + ox, oy, 0, 1 }, { halfW + ox, oy, 1, 1 }, { halfW + ox, h + oy, 1, 0 }, { -halfW + ox, h + oy, 0, 0 } };
                    for (int c = 0; c < 4; c++)
                    {
                        _verts[v++] = (float)lead.X; _verts[v++] = lead.Y; _verts[v++] = (float)lead.Z;
                        _verts[v++] = corner[c, 0]; _verts[v++] = corner[c, 1];
                        _verts[v++] = corner[c, 2]; _verts[v++] = corner[c, 3];
                    }
                    quad++;
                }
                _groupIcon.Add(kv.Key); _groupStart.Add(start); _groupCount.Add(quad - start);
            }

            _gpu.WriteDynamic(_vb, _verts, quad * 4 * BillboardPipeline.FloatsPerVertex);
            _quadCount = quad;
        }

        public override void Draw(GpuContext gpu, FrameInfo f)
        {
            if (_quadCount == 0) return;
            DeviceContext ctx = gpu.Context;
            // Straight down nothing can stand between the camera and an icon: no depth test at all.
            ctx.OutputMerger.SetDepthStencilState(f.Ortho ? gpu.DepthOff : gpu.DepthNoWrite, 0);
            ctx.OutputMerger.SetBlendState(gpu.AlphaBlend);
            _billboards.Bind(gpu);
            ctx.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(_vb, BillboardPipeline.Stride, 0));
            ctx.InputAssembler.SetIndexBuffer(gpu.QuadIndexBuffer, Format.R16_UInt, 0);
            for (int g = 0; g < _groupIcon.Count; g++)
            {
                ctx.PixelShader.SetShaderResource(0, _icons[_groupIcon[g]].View);
                ctx.DrawIndexed(_groupCount[g] * 6, _groupStart[g] * 6, 0);
            }
            ctx.PixelShader.SetShaderResource(0, null);
            ctx.OutputMerger.SetBlendState(null);
        }

        /// <summary>Publishes the finished line parts (each id once, nearest zoom first) to the overlay model when the POI set or the zoom changed.</summary>
        private void UpdateLines(int zd, int bx0, int by0, int version)
        {
            if (Model == null || (version == _lineVersion && zd == _lineZoom && _linesPublished)) return;
            _lineVersion = version; _lineZoom = zd;

            _lineCells.Clear();
            _streamer.CopyReadyLines(zd, bx0, by0, _lineCells);
            _lineAll.Clear();
            foreach (List<StreamedLine> l in _lineCells) _lineAll.AddRange(l);
            _lineAll.Sort((a, b) =>
            {
                int c = a.Id.CompareTo(b.Id);
                return c != 0 ? c : Math.Abs(a.Zoom - zd).CompareTo(Math.Abs(b.Zoom - zd));
            });
            int keep = 0;
            for (int i = 0; i < _lineAll.Count; i++)
                if (i == 0 || _lineAll[i].Id != _lineAll[i - 1].Id) _lineAll[keep++] = _lineAll[i];
            _lineAll.RemoveRange(keep, _lineAll.Count - keep);

            var lines = new List<MapLine>(_lineAll.Count);
            foreach (StreamedLine l in _lineAll)
            {
                lines.Add(new MapLine
                {
                    X = l.X, Z = l.Z,
                    Width = l.Width, R = l.R, G = l.G, B = l.B, A = l.Alpha,
                    CasingWidth = l.OWidth, CasingR = l.OR, CasingG = l.OG, CasingB = l.OB, CasingA = l.OAlpha,
                    Pick = l.Info,
                });
            }
            Model.SetLines(PoiLineSet, lines);
            _linesPublished = true;
        }

        private void ClearLines()
        {
            if (Model != null && _linesPublished) Model.RemoveLines(PoiLineSet);
            _linesPublished = false;
            _lineVersion = -1; _lineZoom = -1;
        }

        /// <summary>Greedy grouping in world space (so panning never regroups): an icon within about one icon width
        /// (at this zoom) of an existing group's lead joins it and takes the next slot of the square spiral; the order
        /// inside a group follows the POI id, so it is stable.</summary>
        private void Group(int zoom, double lat, int tileSize)
        {
            _all.Clear();
            foreach (List<StreamedPoi> list in _cells) _all.AddRange(list);
            // The same POI comes back from several blocks (neighbours reach over their borders; other zooms stay
            // while a new zoom loads). The 2D map keys its icons by POI id, so each id shows once: keep the copy from
            // the block at this zoom (or the nearest zoom).
            _all.Sort((a, b) =>
            {
                int c = a.Id.CompareTo(b.Id);
                return c != 0 ? c : Math.Abs(a.Zoom - zoom).CompareTo(Math.Abs(b.Zoom - zoom));
            });
            int keep = 0;
            for (int i = 0; i < _all.Count; i++)
                if (i == 0 || _all[i].Id != _all[i - 1].Id || _all[i].Id == 0) _all[keep++] = _all[i];
            _all.RemoveRange(keep, _all.Count - keep);

            double mpp = 40075016.686 * Math.Cos(lat * Math.PI / 180.0) / tileSize / Math.Pow(2, zoom);
            double radius = Math.Max(1.0, 16.0 * mpp);                          // ~ half an icon (px) in metres at this zoom
            var cellsOf = new Dictionary<long, List<StreamedPoi>>();
            var order = new Dictionary<StreamedPoi, int>();
            foreach (StreamedPoi p in _all)
            {
                p.Lead = p; p.SlotX = p.SlotY = 0f;
                long cx = (long)Math.Floor(p.X / radius), cz = (long)Math.Floor(p.Z / radius);
                StreamedPoi lead = null;
                for (long dx = -1; dx <= 1 && lead == null; dx++)
                    for (long dz = -1; dz <= 1 && lead == null; dz++)
                    {
                        List<StreamedPoi> leads;
                        if (!cellsOf.TryGetValue(((cx + dx) << 32) ^ ((cz + dz) & 0xFFFFFFFFL), out leads)) continue;
                        foreach (StreamedPoi l in leads)
                        {
                            double ddx = l.X - p.X, ddz = l.Z - p.Z;
                            if (ddx * ddx + ddz * ddz < radius * radius) { lead = l; break; }
                        }
                    }
                if (lead == null)
                {
                    List<StreamedPoi> mine;
                    long key = (cx << 32) ^ (cz & 0xFFFFFFFFL);
                    if (!cellsOf.TryGetValue(key, out mine)) { mine = new List<StreamedPoi>(); cellsOf[key] = mine; }
                    mine.Add(p);
                    order[p] = 0;
                }
                else
                {
                    int o = order[lead] + 1;
                    order[lead] = o;
                    p.Lead = lead;
                    float sx, sy;
                    MapRender.Poi.SameMarkSpiral.GetOffset(o, out sx, out sy);
                    p.SlotX = sx; p.SlotY = sy;
                }
            }
        }

        public override void Dispose()
        {
            ReleaseScene();
            _vb.Dispose();
        }
    }
}
