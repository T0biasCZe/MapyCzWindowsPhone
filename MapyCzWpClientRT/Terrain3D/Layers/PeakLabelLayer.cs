using System;
using System.Collections.Generic;
using System.Diagnostics;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using MapyCzWpClientRT.Terrain3D.Gpu;

namespace MapyCzWpClientRT.Terrain3D.Layers
{
    /// <summary>
    /// One textured quad per summit, standing on the true top and extending upward (name and altitude). Each label is its
    /// own small texture (a handful per scene) rendered by Direct2D at upload time - see <see cref="LabelTextureFactory"/>.
    /// Drawn over the POI icons; the summits are tappable (they register with <see cref="PickingService"/>).
    /// </summary>
    internal sealed class PeakLabelLayer : RenderLayerBase
    {
        private sealed class PeakLabel
        {
            public SharpDX.Direct3D11.Buffer Vertices, Indices;
            public Texture2D Texture;
            public ShaderResourceView View;
        }

        private readonly GpuContext _gpu;
        private readonly BillboardPipeline _billboards;
        private readonly PickingService _picking;
        private readonly List<PeakLabel> _labels = new List<PeakLabel>();

        public PeakLabelLayer(GpuContext gpu, BillboardPipeline billboards, PickingService picking)
        {
            _gpu = gpu;
            _billboards = billboards;
            _picking = picking;
        }

        public override string Name { get { return "peaks"; } }
        public override LayerPass Pass { get { return LayerPass.Billboard; } }
        public override int Order { get { return 10; } }

        public override void SetScene(SceneInfo scene)
        {
            if (scene.Peaks == null || scene.Peaks.Count == 0) return;

            var labelClock = Stopwatch.StartNew();
            using (var factory = new LabelTextureFactory(_gpu.Device))
            {
                Terrain3DLog.Write("peak labels: Direct2D/DirectWrite factory created in " + labelClock.ElapsedMilliseconds + " ms");
                foreach (TerrainPeak peak in scene.Peaks)
                {
                    labelClock.Restart();
                    int w, h;
                    string altitude = Math.Round(peak.Elevation).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " m";
                    Texture2D texture = factory.Create(peak.Name, altitude, out w, out h);
                    Terrain3DLog.Write("peak label '" + (peak.Name ?? "(unnamed)") + " " + altitude + "' rendered in " + labelClock.ElapsedMilliseconds + " ms (" + w + "x" + h + ")");

                    float halfW = w * 0.5f;
                    float y = peak.Elevation;
                    // BL, BR, TR, TL; anchor = bottom-centre, same layout as the POI billboards.
                    var vertices = new float[]
                    {
                        (float)peak.X, y, (float)peak.Z, -halfW, 0, 0, 1,
                        (float)peak.X, y, (float)peak.Z,  halfW, 0, 1, 1,
                        (float)peak.X, y, (float)peak.Z,  halfW, h, 1, 0,
                        (float)peak.X, y, (float)peak.Z, -halfW, h, 0, 0,
                    };
                    var indices = new ushort[] { 0, 1, 2, 0, 2, 3 };

                    _labels.Add(new PeakLabel
                    {
                        Vertices = _gpu.CreateImmutable(vertices, BindFlags.VertexBuffer),
                        Indices = _gpu.CreateImmutable(indices, BindFlags.IndexBuffer),
                        Texture = texture,
                        View = new ShaderResourceView(_gpu.Device, texture),
                    });

                    _picking.AddStatic(new TerrainPickable
                    {
                        X = (float)peak.X, Y = y, Z = (float)peak.Z,
                        WidthPx = w, HeightPx = h,
                        Info = new TerrainPickInfo
                        {
                            IsPeak = true,
                            Title = string.IsNullOrEmpty(peak.Name) ? "Peak" : peak.Name,
                            Subtitle = altitude,
                        },
                    });
                }
            }
        }

        public override void ReleaseScene()
        {
            foreach (var l in _labels) { l.Vertices.Dispose(); l.Indices.Dispose(); l.View.Dispose(); l.Texture.Dispose(); }
            _labels.Clear();
        }

        public override void Draw(GpuContext gpu, FrameInfo f)
        {
            if (_labels.Count == 0) return;
            DeviceContext ctx = gpu.Context;
            ctx.OutputMerger.SetDepthStencilState(f.Ortho ? gpu.DepthOff : gpu.DepthNoWrite, 0);
            ctx.OutputMerger.SetBlendState(gpu.PremultipliedBlend);
            _billboards.Bind(gpu);
            foreach (PeakLabel label in _labels)
            {
                ctx.PixelShader.SetShaderResource(0, label.View);
                ctx.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(label.Vertices, BillboardPipeline.Stride, 0));
                ctx.InputAssembler.SetIndexBuffer(label.Indices, Format.R16_UInt, 0);
                ctx.DrawIndexed(6, 0, 0);
            }
            ctx.PixelShader.SetShaderResource(0, null);
            ctx.OutputMerger.SetBlendState(null);
        }

        public override void Dispose() { ReleaseScene(); }
    }
}
