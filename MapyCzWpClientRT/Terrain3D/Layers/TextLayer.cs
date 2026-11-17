using System;
using System.Collections.Generic;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using MapyCzWpClientRT.Terrain3D.Gpu;

namespace MapyCzWpClientRT.Terrain3D.Layers
{
    /// <summary>
    /// The map's text (place names, road names, house numbers): glyph quads from an atlas, drawn in screen space over
    /// everything. The placement itself runs in <see cref="LabelSystem"/> on a worker; Update hands it a snapshot of the
    /// view (at most ~4 per second, and only when something changed), builds this frame's quads from the last finished
    /// placement and copies newly rasterised glyphs to the atlas texture; Draw is one call.
    /// </summary>
    internal sealed class TextLayer : RenderLayerBase
    {
        private const int MaxTextQuads = 4000;      // every glyph twice (halo pass + fill pass)

        private readonly GpuContext _gpu;
        private readonly MapTextureManager _maps;
        private readonly PickingService _picking;
        private readonly VertexShader _vs;
        private readonly PixelShader _ps;
        private readonly InputLayout _layout;
        private readonly SharpDX.Direct3D11.Buffer _vb;
        private readonly Texture2D _atlasTex;
        private readonly ShaderResourceView _atlasView;
        private readonly float[] _verts = new float[MaxTextQuads * 4 * LabelSystem.FloatsPerVertex];
        private readonly float[] _vpScratch = new float[16];
        private float[] _lastVp = new float[16];

        private SceneInfo _scene;
        private LabelSystem _labels;
        private double _lastRequestMs;
        private int _lastVersion = -1;
        private bool _drawnLast;
        private int _quads;

        public TextLayer(GpuContext gpu, MapTextureManager maps, PickingService picking)
        {
            _gpu = gpu;
            _maps = maps;
            _picking = picking;
            _vs = gpu.CreateVertexShader(TextHlsl.Source, "VSText", new[]
            {
                new InputElement("POSITION", 0, Format.R32G32_Float, 0, 0),
                new InputElement("TEXCOORD", 0, Format.R32G32_Float, 8, 0),
                new InputElement("TEXCOORD", 1, Format.R32G32B32A32_Float, 16, 0),
                new InputElement("TEXCOORD", 2, Format.R32G32B32A32_Float, 32, 0),
            }, out _layout);
            _ps = gpu.CreatePixelShader(TextHlsl.Source, "PSText");
            _vb = gpu.CreateDynamicVertexBuffer(MaxTextQuads * 4 * LabelSystem.FloatsPerVertex * sizeof(float));
            _atlasTex = new Texture2D(gpu.Device, new Texture2DDescription
            {
                Width = GlyphAtlas3D.Size, Height = GlyphAtlas3D.Size, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
            });
            _atlasView = new ShaderResourceView(gpu.Device, _atlasTex);
            maps.TileAdded += OnTileAdded;
            maps.TileRemoved += OnTileRemoved;
        }

        public override string Name { get { return "text"; } }
        public override LayerPass Pass { get { return LayerPass.Text; } }
        public override bool Busy { get { return _labels != null && (_labels.Busy || _labels.Fading); } }

        public override string Describe()
        {
            if (_labels == null) return "";
            return "text " + _labels.StatShown + " shown (" + _labels.StatAccepted + " placed of " + _labels.StatEligible +
                   " eligible, roads " + _labels.StatLinesPlaced + " of " + _labels.StatLinesCandidates + ", pass " +
                   _labels.StatPassMs.ToString("0") + " ms)";
        }

        // ---- scene ----

        public override void SetScene(SceneInfo scene)
        {
            _scene = scene;
            if (scene.Tree != null) _labels = new LabelSystem(scene.Field, scene.Heights, scene.UiScale, Terrain3DLog.Write);
            _lastVersion = -1;
        }

        public override void ReleaseScene()
        {
            if (_labels != null) { _labels.Cancel(); _labels = null; }
            _scene = null;
            _quads = 0;
        }

        public override void OnMapReloaded()
        {
            if (_scene == null) return;
            if (_labels != null) _labels.Cancel();
            _labels = new LabelSystem(_scene.Field, _scene.Heights, _scene.UiScale, Terrain3DLog.Write);
            _lastVersion = -1;
        }

        private void OnTileAdded(MapTileStreamer.Ready r)
        {
            if (_labels != null && r.Labels != null)
                _labels.AddTile(r.Key, (int)(r.Key >> 48), (int)((r.Key >> 24) & 0xFFFFFF), (int)(r.Key & 0xFFFFFF), r.Labels, r.Lines);
        }

        private void OnTileRemoved(long key)
        {
            if (_labels != null) _labels.RemoveTile(key);
        }

        // ---- per frame ----

        public override void Update(FrameInfo f)
        {
            _quads = 0;
            if (_labels == null || _scene == null || !Enabled) return;

            // Send a snapshot to the placement worker: at most ~4 per second, and only when the view,
            // the label set or the on-screen icons changed.
            double now = f.NowMs;
            Matrix m = f.ViewProj;
            _vpScratch[0] = m.M11; _vpScratch[1] = m.M12; _vpScratch[2] = m.M13; _vpScratch[3] = m.M14;
            _vpScratch[4] = m.M21; _vpScratch[5] = m.M22; _vpScratch[6] = m.M23; _vpScratch[7] = m.M24;
            _vpScratch[8] = m.M31; _vpScratch[9] = m.M32; _vpScratch[10] = m.M33; _vpScratch[11] = m.M34;
            _vpScratch[12] = m.M41; _vpScratch[13] = m.M42; _vpScratch[14] = m.M43; _vpScratch[15] = m.M44;
            bool moved = false;
            for (int i = 0; i < 16; i++) if (_vpScratch[i] != _lastVp[i]) { moved = true; break; }
            int version = _labels.Version;
            double minGap = f.Throttled ? 500.0 : 250.0;
            if (!_labels.Busy && now - _lastRequestMs >= minGap && (moved || version != _lastVersion || !_drawnLast))
            {
                _lastRequestMs = now;
                _lastVersion = version;
                Array.Copy(_vpScratch, _lastVp, 16);

                var inUse = new HashSet<long>();
                _maps.CollectInUse(inUse, 40);

                var obstacles = new float[_picking.Count * 4];
                int oc = 0;
                foreach (TerrainPickable p in _picking.Items)
                {
                    float l, t, r, b, w;
                    if (!f.ScreenRect(p, out l, out t, out r, out b, out w)) continue;
                    if (r < 0 || l > f.WidthPx || b < 0 || t > f.HeightPx) continue;
                    obstacles[oc * 4] = l; obstacles[oc * 4 + 1] = t; obstacles[oc * 4 + 2] = r; obstacles[oc * 4 + 3] = b;
                    oc++;
                }
                _labels.RequestPass(new LabelSnapshot
                {
                    ViewProj = (float[])_vpScratch.Clone(),
                    EyeX = f.Eye.X, EyeY = f.Eye.Y, EyeZ = f.Eye.Z,
                    Exaggeration = f.Exaggeration, Curvature = f.Curvature,
                    Width = f.WidthPx, Height = f.HeightPx, Ortho = f.Ortho,
                    InUse = inUse, Obstacles = obstacles, ObstacleCount = oc,
                });
            }

            int quads = _labels.BuildQuads(_vpScratch, f.Eye.X, f.Eye.Z, f.Exaggeration, f.Curvature, f.WidthPx, f.HeightPx, now, _verts, MaxTextQuads);
            _drawnLast = quads > 0;

            // New glyphs rasterised since last frame: copy just the touched rows to the atlas texture.
            _labels.Atlas.CopyDirtyTo((pixels, y0, y1) =>
            {
                int pitch = GlyphAtlas3D.Size * 4;
                using (var stream = DataStream.Create(pixels, true, false))
                {
                    var box = new DataBox(stream.DataPointer + y0 * pitch, pitch, 0);
                    _gpu.Context.UpdateSubresource(box, _atlasTex, 0, new ResourceRegion(0, y0, 0, GlyphAtlas3D.Size, y1, 1));
                }
            });
            if (quads == 0) return;

            _gpu.WriteDynamic(_vb, _verts, quads * 4 * LabelSystem.FloatsPerVertex);
            _quads = quads;
        }

        public override void Draw(GpuContext gpu, FrameInfo f)
        {
            if (_quads == 0) return;
            DeviceContext ctx = gpu.Context;
            ctx.OutputMerger.SetDepthStencilState(gpu.TextMasked, 1);       // not over a 3D model (stencil 1)
            ctx.OutputMerger.SetBlendState(gpu.PremultipliedBlend);
            ctx.InputAssembler.InputLayout = _layout;
            ctx.VertexShader.Set(_vs);
            ctx.PixelShader.Set(_ps);
            ctx.PixelShader.SetSampler(0, gpu.LinearClamp);
            ctx.PixelShader.SetShaderResource(0, _atlasView);
            ctx.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(_vb, LabelSystem.FloatsPerVertex * sizeof(float), 0));
            ctx.InputAssembler.SetIndexBuffer(gpu.QuadIndexBuffer, Format.R16_UInt, 0);
            ctx.DrawIndexed(_quads * 6, 0, 0);
            ctx.PixelShader.SetShaderResource(0, null);
            ctx.OutputMerger.SetBlendState(null);
        }

        public override void Dispose()
        {
            _maps.TileAdded -= OnTileAdded;
            _maps.TileRemoved -= OnTileRemoved;
            ReleaseScene();
            _atlasView.Dispose(); _atlasTex.Dispose();
            _vb.Dispose();
            _ps.Dispose(); _layout.Dispose(); _vs.Dispose();
        }
    }
}
