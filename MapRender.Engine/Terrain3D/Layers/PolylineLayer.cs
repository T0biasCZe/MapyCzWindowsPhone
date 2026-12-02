using System;
using System.Collections.Generic;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using MapyCzWpClientRT.Terrain3D.Gpu;

namespace MapyCzWpClientRT.Terrain3D.Layers
{
    /// <summary>
    /// Lines laid on the ground: the POI lines (cable cars, lifts, metro), the navigation route, a recorded track - every line set of
    /// the <see cref="OverlayModel"/>. Each segment is a ribbon of constant screen width (the vertex shader builds it from the two end
    /// points), casings first and then the main strokes, in set order. All sets are one vertex buffer and one draw call.
    /// Rebuilt when the model changes, and now and then in 3D so the lines follow terrain that has refined since.
    /// </summary>
    internal sealed class PolylineLayer : RenderLayerBase
    {
        private const int MaxQuads = 16384;   // = GpuContext.SharedQuadCapacity, the most a 16-bit index buffer can address
        private const int FloatsPerVertex = 14;

        private readonly GpuContext _gpu;
        private readonly VertexShader _vs;
        private readonly PixelShader _ps;
        private readonly InputLayout _layout;
        private readonly SharpDX.Direct3D11.Buffer _vb;
        private readonly float[] _verts = new float[MaxQuads * 4 * FloatsPerVertex];

        private SceneInfo _scene;
        private int _quadCount, _builtVersion = -1, _builtOrtho = -1, _framesSinceBuild;

        /// <summary>Where the lines come from; set by the renderer.</summary>
        public OverlayModel Model;

        public PolylineLayer(GpuContext gpu)
        {
            _gpu = gpu;
            _vs = gpu.CreateVertexShader(LineHlsl.Source, "VSLine", new[]
            {
                new InputElement("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new InputElement("TEXCOORD", 0, Format.R32G32B32_Float, 12, 0),
                new InputElement("TEXCOORD", 1, Format.R32G32B32A32_Float, 24, 0),
                new InputElement("COLOR", 0, Format.R32G32B32A32_Float, 40, 0),
            }, out _layout);
            _ps = gpu.CreatePixelShader(LineHlsl.Source, "PSLine");
            _vb = gpu.CreateDynamicVertexBuffer(MaxQuads * 4 * FloatsPerVertex * sizeof(float));
        }

        public override string Name { get { return "lines"; } }
        public override LayerPass Pass { get { return LayerPass.Overlay; } }

        public override void SetScene(SceneInfo scene) { _scene = scene; _builtVersion = -1; }

        public override void ReleaseScene() { _scene = null; _quadCount = 0; _builtVersion = -1; }

        public override void OnMapReloaded() { _builtVersion = -1; }

        public override void Update(FrameInfo f)
        {
            _quadCount = 0;
            if (!Enabled || _scene == null || Model == null) return;

            int ortho = f.Ortho ? 1 : 0;
            _framesSinceBuild++;
            bool refresh = !f.Ortho && _framesSinceBuild > 120;
            if (Model.LineVersion == _builtVersion && ortho == _builtOrtho && !refresh) { _quadCount = _lastQuads; return; }
            _builtVersion = Model.LineVersion; _builtOrtho = ortho; _framesSinceBuild = 0;

            foreach (KeyValuePair<string, List<MapLine>> set in Model.LineSets)
                foreach (MapLine line in set.Value) line.Placed = PlaceLine(line);

            int v = 0, quad = 0;
            for (int pass = 0; pass < 2; pass++)                    // casings first, then the main strokes on top
            {
                foreach (KeyValuePair<string, List<MapLine>> set in Model.LineSets)
                {
                    foreach (MapLine line in set.Value)
                    {
                        float width = pass == 0 ? line.CasingWidth : line.Width;
                        float alpha = pass == 0 ? line.CasingA : line.A;
                        if (width <= 0f || alpha <= 0f) continue;
                        if (!line.Placed) continue;
                        float r = pass == 0 ? line.CasingR : line.R, g = pass == 0 ? line.CasingG : line.G, b = pass == 0 ? line.CasingB : line.B;
                        double[] x = line.LocalX, z = line.LocalZ;
                        float[] y = line.LocalY;
                        for (int k = 0; k + 1 < x.Length && quad < MaxQuads; k++)
                        {
                            for (int c = 0; c < 4; c++)
                            {
                                float endSel = (c == 1 || c == 2) ? 1f : 0f;
                                float side = (c == 0 || c == 1) ? -1f : 1f;
                                _verts[v++] = (float)x[k]; _verts[v++] = y[k]; _verts[v++] = (float)z[k];
                                _verts[v++] = (float)x[k + 1]; _verts[v++] = y[k + 1]; _verts[v++] = (float)z[k + 1];
                                _verts[v++] = endSel; _verts[v++] = side; _verts[v++] = width * 0.5f; _verts[v++] = 0f;
                                _verts[v++] = r; _verts[v++] = g; _verts[v++] = b; _verts[v++] = alpha;
                            }
                            quad++;
                        }
                    }
                }
            }
            _lastQuads = quad;
            _quadCount = quad;
            if (quad > 0) _gpu.WriteDynamic(_vb, _verts, quad * 4 * FloatsPerVertex);
        }

        private int _lastQuads;

        /// <summary>The line's positions in the renderer's frame, with ground heights (re-read on every rebuild: finer terrain may have arrived).
        /// False when it cannot be placed.</summary>
        private bool PlaceLine(MapLine line)
        {
            double[] x = line.X, z = line.Z;
            if (x == null || z == null)
            {
                if (line.Lat == null || line.Lon == null) return false;
                if (line.LocalX == null || line.LocalX.Length != line.Lat.Length || !ReferenceEquals(line.LocalScene, _scene))
                {
                    line.LocalScene = _scene;
                    line.LocalX = new double[line.Lat.Length];
                    line.LocalZ = new double[line.Lat.Length];
                    for (int i = 0; i < line.Lat.Length; i++)
                        _scene.Field.LatLonToLocal(line.Lat[i], line.Lon[i], out line.LocalX[i], out line.LocalZ[i]);
                }
            }
            else
            {
                line.LocalX = x; line.LocalZ = z;
            }
            int n = line.LocalX.Length;
            if (n < 2) return false;
            if (line.LocalY == null || line.LocalY.Length != n) line.LocalY = new float[n];
            for (int i = 0; i < n; i++) line.LocalY[i] = _scene.Heights.HeightAt(line.LocalX[i], line.LocalZ[i]) + 3f;
            return true;
        }

        public override void Draw(GpuContext gpu, FrameInfo f)
        {
            if (_quadCount == 0) return;
            DeviceContext ctx = gpu.Context;
            ctx.OutputMerger.SetDepthStencilState(f.Ortho ? gpu.DepthOff : gpu.DepthNoWrite, 0);
            ctx.OutputMerger.SetBlendState(gpu.AlphaBlend);
            ctx.InputAssembler.InputLayout = _layout;
            ctx.VertexShader.Set(_vs);
            ctx.PixelShader.Set(_ps);
            ctx.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(_vb, FloatsPerVertex * sizeof(float), 0));
            ctx.InputAssembler.SetIndexBuffer(gpu.QuadIndexBuffer, Format.R16_UInt, 0);
            ctx.DrawIndexed(_quadCount * 6, 0, 0);
            ctx.OutputMerger.SetBlendState(null);
        }

        public override void Dispose()
        {
            _vb.Dispose();
            _ps.Dispose(); _layout.Dispose(); _vs.Dispose();
        }
    }
}
