using System;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.D3DCompiler;
using SharpDX.DXGI;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;

namespace MapyCzWpClientRT
{
    /// <summary>
    /// A more visually convincing S6/S7 follow-up: a real rotating, lit 3D cube, rather than the
    /// flat hillshade quad. Same device/swapchain plumbing already proven working by
    /// <see cref="DirectXSpikeHost"/> - this class only owns its own shader, geometry, constant
    /// buffer and depth buffer, and draws into whatever RenderTargetView it's handed, exactly
    /// like <c>MapRender.D3D.HillshadeRenderer</c> does.
    ///
    /// Deliberately its own small shader rather than reusing Hillshade.hlsl - a per-vertex
    /// lit solid needs a completely different pipeline (real vertex/index buffers with
    /// POSITION/NORMAL/COLOR, a world/view/projection transform, a depth buffer) from a
    /// full-screen decoded-texture quad.
    /// </summary>
    internal sealed class RotatingCubeRenderer : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct CubeVertex
        {
            public Vector3 Position;
            public Vector3 Normal;
            public Vector3 Color;
        }

        // Matches the HLSL cbuffer below field-for-field - two 4x4 matrices (64 bytes each) then
        // three (float3 + pad) pairs (16 bytes each), all already 16-byte aligned so no manual
        // padding juggling needed beyond the explicit _pad fields.
        [StructLayout(LayoutKind.Sequential)]
        private struct CubeConstants
        {
            public Matrix WorldViewProj;
            public Matrix World;
            public Vector3 LightDir; public float _pad0;
            public Vector3 LightColor; public float _pad1;
            public Vector3 AmbientColor; public float _pad2;
        }

        private const string Hlsl = @"
cbuffer CubeConstants : register(b0)
{
    matrix WorldViewProj;
    matrix World;
    float3 LightDir;    float _pad0;
    float3 LightColor;  float _pad1;
    float3 AmbientColor; float _pad2;
};

struct VSIn
{
    float3 pos    : POSITION;
    float3 normal : NORMAL;
    float3 color  : COLOR;
};

struct VSOut
{
    float4 pos    : SV_POSITION;
    float3 normal : NORMAL0;
    float3 color  : COLOR0;
};

// WorldViewProj/World are uploaded pre-transposed from the CPU side (SharpDX.Matrix is
// row-major; HLSL's default cbuffer packing is column-major) so this ordinary row-vector
// mul(v, M) form is correct - the standard SharpDX+HLSL pairing. If the cube ever looks
// inside-out or stretched wrong, this transpose convention is the first thing to check.
VSOut VSMain(VSIn i)
{
    VSOut o;
    o.pos = mul(float4(i.pos, 1.0), WorldViewProj);
    o.normal = normalize(mul(float4(i.normal, 0.0), World).xyz);
    o.color = i.color;
    return o;
}

float4 PSMain(VSOut i) : SV_TARGET
{
    float3 n = normalize(i.normal);
    float diffuse = saturate(dot(n, -LightDir));
    float3 lit = i.color * (AmbientColor + LightColor * diffuse);
    return float4(saturate(lit), 1.0);
}
";

        private readonly Device _device;
        private readonly DeviceContext _context;

        private VertexShader _vertexShader;
        private PixelShader _pixelShader;
        private InputLayout _inputLayout;
        private SharpDX.Direct3D11.Buffer _vertexBuffer;
        private SharpDX.Direct3D11.Buffer _indexBuffer;
        private SharpDX.Direct3D11.Buffer _constantBuffer;
        private Texture2D _depthTexture;
        private DepthStencilView _depthView;
        private RasterizerState _rasterizerState;

        private int _indexCount;
        private int _depthWidth, _depthHeight;

        public RotatingCubeRenderer(Device device, DeviceContext context)
        {
            _device = device;
            _context = context;

            using (var vsBytecode = Compile("VSMain", "vs_4_0_level_9_3"))
            {
                _vertexShader = new VertexShader(_device, vsBytecode);
                _inputLayout = new InputLayout(_device, vsBytecode, new[]
                {
                    new InputElement("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                    new InputElement("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
                    new InputElement("COLOR", 0, Format.R32G32B32_Float, 24, 0),
                });
            }
            using (var psBytecode = Compile("PSMain", "ps_4_0_level_9_3"))
                _pixelShader = new PixelShader(_device, psBytecode);

            BuildCubeGeometry();

            _constantBuffer = new SharpDX.Direct3D11.Buffer(_device, Utilities.SizeOf<CubeConstants>(),
                ResourceUsage.Dynamic, BindFlags.ConstantBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);

            // Culling deliberately OFF: getting all six faces' winding order right by hand,
            // untestable from this sandbox (no GPU here), is a real way to end up with silently
            // invisible faces. A depth buffer (below) already gives correct draw order without
            // needing culling for correctness - this trades a little fill rate for one less way
            // for the demo to look subtly wrong on first run.
            _rasterizerState = new RasterizerState(_device, new RasterizerStateDescription
            {
                CullMode = CullMode.None,
                FillMode = FillMode.Solid,
                IsDepthClipEnabled = true,
            });
        }

        private static ShaderBytecode Compile(string entryPoint, string profile)
        {
            CompilationResult result = ShaderBytecode.Compile(Hlsl, entryPoint, profile, ShaderFlags.None, EffectFlags.None);
            if (result.HasErrors || result.Bytecode == null)
                throw new InvalidOperationException("CubeDemo.hlsl [" + entryPoint + "/" + profile + "] compile failed: " + result.Message);
            return result.Bytecode;
        }

        /// <summary>Standard 24-vertex (4 per face, hard-edge/flat-shaded) unit cube, one
        /// distinct color per face purely so it visibly reads as a real 3D object rotating -
        /// without per-face color a rotating cube can look like a static textured quad at a
        /// glance.</summary>
        private void BuildCubeGeometry()
        {
            Vector3 red = new Vector3(0.85f, 0.2f, 0.2f);
            Vector3 cyan = new Vector3(0.2f, 0.8f, 0.85f);
            Vector3 green = new Vector3(0.25f, 0.8f, 0.3f);
            Vector3 magenta = new Vector3(0.8f, 0.25f, 0.75f);
            Vector3 blue = new Vector3(0.25f, 0.35f, 0.85f);
            Vector3 yellow = new Vector3(0.85f, 0.8f, 0.2f);

            // (normal, 4 corners, color) per face - corners listed in no particular winding
            // order since CullMode.None makes winding irrelevant here.
            var faces = new[]
            {
                Tuple.Create(new Vector3(1, 0, 0), new[] { new Vector3(1,-1,-1), new Vector3(1,1,-1), new Vector3(1,1,1), new Vector3(1,-1,1) }, red),
                Tuple.Create(new Vector3(-1, 0, 0), new[] { new Vector3(-1,-1,1), new Vector3(-1,1,1), new Vector3(-1,1,-1), new Vector3(-1,-1,-1) }, cyan),
                Tuple.Create(new Vector3(0, 1, 0), new[] { new Vector3(-1,1,-1), new Vector3(-1,1,1), new Vector3(1,1,1), new Vector3(1,1,-1) }, green),
                Tuple.Create(new Vector3(0, -1, 0), new[] { new Vector3(-1,-1,1), new Vector3(-1,-1,-1), new Vector3(1,-1,-1), new Vector3(1,-1,1) }, magenta),
                Tuple.Create(new Vector3(0, 0, 1), new[] { new Vector3(-1,-1,1), new Vector3(1,-1,1), new Vector3(1,1,1), new Vector3(-1,1,1) }, blue),
                Tuple.Create(new Vector3(0, 0, -1), new[] { new Vector3(1,-1,-1), new Vector3(-1,-1,-1), new Vector3(-1,1,-1), new Vector3(1,1,-1) }, yellow),
            };

            var vertices = new CubeVertex[24];
            var indices = new int[36];
            for (int f = 0; f < 6; f++)
            {
                Vector3 normal = faces[f].Item1;
                Vector3[] corners = faces[f].Item2;
                Vector3 color = faces[f].Item3;
                for (int c = 0; c < 4; c++)
                    vertices[f * 4 + c] = new CubeVertex { Position = corners[c], Normal = normal, Color = color };

                int b = f * 4;
                int ib = f * 6;
                indices[ib + 0] = b + 0; indices[ib + 1] = b + 1; indices[ib + 2] = b + 2;
                indices[ib + 3] = b + 0; indices[ib + 4] = b + 2; indices[ib + 5] = b + 3;
            }
            _indexCount = indices.Length;

            using (var stream = DataStream.Create(vertices, true, false))
                _vertexBuffer = new SharpDX.Direct3D11.Buffer(_device, stream, new BufferDescription
                {
                    SizeInBytes = vertices.Length * Utilities.SizeOf<CubeVertex>(),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.VertexBuffer,
                });
            using (var stream = DataStream.Create(indices, true, false))
                _indexBuffer = new SharpDX.Direct3D11.Buffer(_device, stream, new BufferDescription
                {
                    SizeInBytes = indices.Length * sizeof(int),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.IndexBuffer,
                });
        }

        private void EnsureDepthBuffer(int width, int height)
        {
            if (_depthView != null && _depthWidth == width && _depthHeight == height) return;
            _depthView?.Dispose();
            _depthTexture?.Dispose();

            _depthTexture = new Texture2D(_device, new Texture2DDescription
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.D24_UNorm_S8_UInt,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.DepthStencil,
            });
            _depthView = new DepthStencilView(_device, _depthTexture);
            _depthWidth = width;
            _depthHeight = height;
        }

        /// <summary>Draws one frame of the rotating cube, lit by a fixed-direction light (the
        /// cube rotating THROUGH the fixed light is what makes shading changes visible - no
        /// need to animate the light itself). <paramref name="elapsedSeconds"/> drives rotation
        /// speed directly - not frame count - so speed stays constant regardless of frame rate.
        /// </summary>
        public void Render(RenderTargetView target, int widthPx, int heightPx, double elapsedSeconds)
        {
            widthPx = Math.Max(1, widthPx);
            heightPx = Math.Max(1, heightPx);
            EnsureDepthBuffer(widthPx, heightPx);

            float t = (float)elapsedSeconds;
            Matrix world = Matrix.RotationY(t * 0.8f) * Matrix.RotationX(0.35f + 0.1f * (float)Math.Sin(t * 0.5));
            Matrix view = Matrix.LookAtLH(new Vector3(0, 0, -4.2f), Vector3.Zero, Vector3.UnitY);
            float aspect = (float)widthPx / heightPx;
            Matrix proj = Matrix.PerspectiveFovLH((float)(Math.PI / 4.0), aspect, 0.1f, 100f);

            var constants = new CubeConstants
            {
                WorldViewProj = Matrix.Transpose(world * view * proj),
                World = Matrix.Transpose(world),
                LightDir = Vector3.Normalize(new Vector3(0.4f, -0.6f, 0.7f)),
                LightColor = new Vector3(1.0f, 0.98f, 0.9f),
                AmbientColor = new Vector3(0.18f, 0.18f, 0.22f),
            };

            DataStream cbStream;
            _context.MapSubresource(_constantBuffer, MapMode.WriteDiscard, MapFlags.None, out cbStream);
            using (cbStream) cbStream.Write(constants);
            _context.UnmapSubresource(_constantBuffer, 0);

            _context.ClearDepthStencilView(_depthView, DepthStencilClearFlags.Depth, 1.0f, 0);
            _context.OutputMerger.SetRenderTargets(_depthView, target);
            _context.Rasterizer.SetViewport(new Viewport(0, 0, widthPx, heightPx, 0f, 1f));
            _context.Rasterizer.State = _rasterizerState;

            _context.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
            _context.InputAssembler.InputLayout = _inputLayout;
            _context.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(_vertexBuffer, Utilities.SizeOf<CubeVertex>(), 0));
            _context.InputAssembler.SetIndexBuffer(_indexBuffer, Format.R32_UInt, 0);
            _context.VertexShader.Set(_vertexShader);
            _context.PixelShader.Set(_pixelShader);
            _context.VertexShader.SetConstantBuffer(0, _constantBuffer);
            _context.PixelShader.SetConstantBuffer(0, _constantBuffer);

            _context.DrawIndexed(_indexCount, 0, 0);
        }

        public void Dispose()
        {
            _depthView?.Dispose();
            _depthTexture?.Dispose();
            _rasterizerState?.Dispose();
            _constantBuffer?.Dispose();
            _indexBuffer?.Dispose();
            _vertexBuffer?.Dispose();
            _inputLayout?.Dispose();
            _pixelShader?.Dispose();
            _vertexShader?.Dispose();
        }
    }
}
