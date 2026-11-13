using System;
using SharpDX.Direct3D11;
using SharpDX.DXGI;

namespace MapyCzWpClientRT.Terrain3D.Gpu
{
    /// <summary>
    /// The shader pair every billboard layer shares (POI icons, summit labels, later GPS marker and pins): a quad whose
    /// anchor sits in the world and whose corners are a fixed number of screen pixels away, so it stays the same size
    /// and faces the camera. Vertex layout (7 floats): anchor x,y,z (local metres; y = real altitude, exaggeration is
    /// applied in the shader), corner x,y (SCREEN pixels from the anchor, y up), u,v.
    /// </summary>
    internal sealed class BillboardPipeline : IDisposable
    {
        public const int FloatsPerVertex = 7;
        public const int Stride = FloatsPerVertex * sizeof(float);

        private readonly VertexShader _vs;
        private readonly PixelShader _ps;
        private readonly InputLayout _layout;

        public BillboardPipeline(GpuContext gpu)
        {
            _vs = gpu.CreateVertexShader(BillboardHlsl.Source, "VSBillboard", new[]
            {
                new InputElement("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new InputElement("TEXCOORD", 0, Format.R32G32_Float, 12, 0),
                new InputElement("TEXCOORD", 1, Format.R32G32_Float, 20, 0),
            }, out _layout);
            _ps = gpu.CreatePixelShader(BillboardHlsl.Source, "PSBillboard");
        }

        /// <summary>Sets the input layout, both shaders and the linear sampler. Depth and blend are the caller's choice.</summary>
        public void Bind(GpuContext gpu)
        {
            DeviceContext ctx = gpu.Context;
            ctx.InputAssembler.InputLayout = _layout;
            ctx.VertexShader.Set(_vs);
            ctx.PixelShader.Set(_ps);
            ctx.PixelShader.SetSampler(0, gpu.LinearClamp);
        }

        public void Dispose()
        {
            _ps.Dispose(); _layout.Dispose(); _vs.Dispose();
        }
    }
}
