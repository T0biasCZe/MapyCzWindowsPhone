using System;
using System.Collections.Generic;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using MapyCzWpClientRT.Terrain3D.Gpu;

namespace MapyCzWpClientRT.Terrain3D.Layers
{
    /// <summary>
    /// Sprites standing on the map: the GPS position, search result pins, a skier - every marker set of the <see cref="OverlayModel"/>.
    /// A marker is a camera-facing quad of constant pixel size anchored to a lat/lon (an optional screen rotation turns heading arrows).
    /// The quads are rebuilt every frame (there are few), grouped by sprite so each sprite is one draw call; tappable ones register
    /// with <see cref="PickingService"/>, which also makes the map text keep clear of them. Depth-TESTED (a ridge hides them),
    /// not depth-written. Drawn over the POI icons and summit labels.
    /// </summary>
    internal sealed class MarkerLayer : RenderLayerBase
    {
        private const int MaxQuads = 1000;

        private sealed class GpuSprite
        {
            public OverlayTexture Source;
            public Texture2D Texture;
            public ShaderResourceView View;
            public int Start, Count;        // this frame's quads
        }

        private readonly GpuContext _gpu;
        private readonly BillboardPipeline _billboards;
        private readonly PickingService _picking;
        private readonly SharpDX.Direct3D11.Buffer _vb;
        private readonly float[] _verts = new float[MaxQuads * 4 * BillboardPipeline.FloatsPerVertex];
        private readonly Dictionary<string, GpuSprite> _sprites = new Dictionary<string, GpuSprite>();
        private readonly List<GpuSprite> _drawn = new List<GpuSprite>();
        private readonly Dictionary<GpuSprite, List<KeyValuePair<string, MapMarker>>> _byTexture = new Dictionary<GpuSprite, List<KeyValuePair<string, MapMarker>>>();

        private SceneInfo _scene;
        private int _quadCount;

        /// <summary>Where the markers come from; set by the renderer.</summary>
        public OverlayModel Model;

        /// <summary>The model layer, whose models hide the markers that ask for it (<see cref="MapMarker.HideUnderModel"/>).</summary>
        public ModelLayer Models;

        private const float UnderModelMeters = 10f;

        public MarkerLayer(GpuContext gpu, BillboardPipeline billboards, PickingService picking)
        {
            _gpu = gpu;
            _billboards = billboards;
            _picking = picking;
            _vb = gpu.CreateDynamicVertexBuffer(MaxQuads * 4 * BillboardPipeline.FloatsPerVertex * sizeof(float));
        }

        public override string Name { get { return "markers"; } }
        public override LayerPass Pass { get { return LayerPass.Billboard; } }
        public override int Order { get { return 20; } }

        public override void SetScene(SceneInfo scene) { _scene = scene; }

        public override void ReleaseScene() { _scene = null; _quadCount = 0; _drawn.Clear(); }

        /// <summary>Uploads sprites the model defined (or redefined) since last time.</summary>
        private GpuSprite GetSprite(string id)
        {
            OverlayTexture source;
            if (!Model.TryGetTexture(id, out source)) return null;
            GpuSprite s;
            if (_sprites.TryGetValue(id, out s))
            {
                if (ReferenceEquals(s.Source, source)) return s;
                s.View.Dispose(); s.Texture.Dispose();
                _byTexture.Remove(s);
            }
            Texture2D texture = _gpu.CreateTextureFromArgb(source.Width, source.Height, source.Argb);
            s = new GpuSprite { Source = source, Texture = texture, View = new ShaderResourceView(_gpu.Device, texture) };
            _sprites[id] = s;
            return s;
        }

        public override void Update(FrameInfo f)
        {
            _quadCount = 0;
            _drawn.Clear();
            if (!Enabled || _scene == null || Model == null) return;

            foreach (var list in _byTexture.Values) list.Clear();
            int total = 0;
            foreach (KeyValuePair<string, List<MapMarker>> set in Model.MarkerSets)
            {
                foreach (MapMarker m in set.Value)
                {
                    if (total >= MaxQuads) break;
                    GpuSprite sprite = m.Texture != null ? GetSprite(m.Texture) : null;
                    if (sprite == null) continue;
                    if (m.HideUnderModel && Models != null && IsUnderModel(m)) continue;
                    List<KeyValuePair<string, MapMarker>> list;
                    if (!_byTexture.TryGetValue(sprite, out list)) { list = new List<KeyValuePair<string, MapMarker>>(); _byTexture[sprite] = list; }
                    list.Add(new KeyValuePair<string, MapMarker>(set.Key, m));
                    total++;
                }
            }
            if (total == 0) return;

            int quad = 0;
            foreach (var kv in _byTexture)
            {
                if (kv.Value.Count == 0) continue;
                GpuSprite sprite = kv.Key;
                OverlayTexture t = sprite.Source;
                sprite.Start = quad;
                foreach (KeyValuePair<string, MapMarker> entry in kv.Value)
                {
                    MapMarker m = entry.Value;
                    double x, z;
                    _scene.Field.LatLonToLocal(m.Lat, m.Lon, out x, out z);
                    float y = _scene.Heights.HeightAt(x, z) + m.LiftMeters;

                    float s = m.Scale;
                    float left = -t.AnchorX * s, right = (t.Width - t.AnchorX) * s;
                    float top = t.AnchorY * s, bottom = -(t.Height - t.AnchorY) * s;      // y up from the anchor
                    double rad = m.Rotation * Math.PI / 180.0;
                    float cos = (float)Math.Cos(rad), sin = (float)Math.Sin(rad);
                    float[,] corner = { { left, bottom, 0, 1 }, { right, bottom, 1, 1 }, { right, top, 1, 0 }, { left, top, 0, 0 } };
                    int v = quad * 4 * BillboardPipeline.FloatsPerVertex;
                    for (int c = 0; c < 4; c++)
                    {
                        float cx = corner[c, 0], cy = corner[c, 1];
                        _verts[v++] = (float)x; _verts[v++] = y; _verts[v++] = (float)z;
                        _verts[v++] = cx * cos + cy * sin; _verts[v++] = -cx * sin + cy * cos;     // clockwise on screen (y up)
                        _verts[v++] = corner[c, 2]; _verts[v++] = corner[c, 3];
                    }
                    quad++;

                    if (m.Tappable)
                    {
                        _picking.AddDynamic(new TerrainPickable
                        {
                            X = (float)x, Y = y, Z = (float)z,
                            WidthPx = t.Width * s, HeightPx = t.Height * s,
                            OffXPx = (t.Width * 0.5f - t.AnchorX) * s,
                            OffYPx = (t.Height - t.AnchorY) * s,
                            Info = new TerrainPickInfo { Title = m.Title, Source = "marker:" + entry.Key, PoiId = m.Id, Lat = m.Lat, Lon = m.Lon },
                        });
                    }
                }
                sprite.Count = quad - sprite.Start;
                _drawn.Add(sprite);
            }
            _gpu.WriteDynamic(_vb, _verts, quad * 4 * BillboardPipeline.FloatsPerVertex);
            _quadCount = quad;
        }

        private bool IsUnderModel(MapMarker m)
        {
            IList<float> anchors = Models.Anchors;
            if (anchors.Count == 0) return false;
            double x, z;
            _scene.Field.LatLonToLocal(m.Lat, m.Lon, out x, out z);
            for (int i = 0; i + 1 < anchors.Count; i += 2)
            {
                double dx = anchors[i] - x, dz = anchors[i + 1] - z;
                if (dx * dx + dz * dz < UnderModelMeters * UnderModelMeters) return true;
            }
            return false;
        }

        public override void Draw(GpuContext gpu, FrameInfo f)
        {
            if (_quadCount == 0) return;
            DeviceContext ctx = gpu.Context;
            ctx.OutputMerger.SetDepthStencilState(f.Ortho ? gpu.DepthOff : gpu.DepthNoWrite, 0);
            ctx.OutputMerger.SetBlendState(gpu.AlphaBlend);
            _billboards.Bind(gpu);
            ctx.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(_vb, BillboardPipeline.Stride, 0));
            ctx.InputAssembler.SetIndexBuffer(gpu.QuadIndexBuffer, Format.R16_UInt, 0);
            foreach (GpuSprite s in _drawn)
            {
                ctx.PixelShader.SetShaderResource(0, s.View);
                ctx.DrawIndexed(s.Count * 6, s.Start * 6, 0);
            }
            ctx.PixelShader.SetShaderResource(0, null);
            ctx.OutputMerger.SetBlendState(null);
        }

        public override void Dispose()
        {
            foreach (GpuSprite s in _sprites.Values) { s.View.Dispose(); s.Texture.Dispose(); }
            _sprites.Clear();
            _vb.Dispose();
        }
    }
}
