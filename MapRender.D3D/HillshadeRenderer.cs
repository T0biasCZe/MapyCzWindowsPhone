using System;
using SharpDX;
using SharpDX.D3DCompiler;
using SharpDX.DXGI;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;

namespace MapRender.D3D
{
    /// <summary>
    /// Phase 4b: the actual cross-platform GPU hillshade renderer - owns everything except
    /// device creation and final-surface presentation, which are genuinely per-platform (see
    /// RENDERER-PLAN.md's Phase 4b section: WPF's D3DImage shared-texture trick vs WP8.1's
    /// DrawingSurface). This class only needs an already-created Device/DeviceContext handed
    /// in, and draws into whatever RenderTargetView the caller supplies - it never creates a
    /// swap chain or window surface itself, so the same class works for an offscreen
    /// render-to-texture verification harness (see Br4Decoder's `hillshadetest` command) and
    /// a live windowed host equally.
    /// </summary>
    public sealed class HillshadeRenderer : IDisposable
    {
        private readonly Device _device;
        private readonly DeviceContext _context;

        private VertexShader _vertexShader;
        private PixelShader _pixelShader;
        private PixelShader _pixelShaderTranslucent;
        private InputLayout _inputLayout;
        private SharpDX.Direct3D11.Buffer _quadVertexBuffer;
        private SamplerState _sampler;
        private SharpDX.Direct3D11.Buffer _constantBuffer;

        private const int QuadVertexStride = 4 * sizeof(float); // float2 pos + float2 uv

        private Texture2D _elevationTexture;
        private ShaderResourceView _elevationSrv;
        private Texture2D _vectorTexture;
        private ShaderResourceView _vectorSrv;

        public HillshadeConstants Constants;

        public HillshadeRenderer(Device device, DeviceContext context)
        {
            _device = device;
            _context = context;

            using (var vsBytecode = Compile("VSMain", "vs_4_0_level_9_3"))
            {
                _vertexShader = new VertexShader(_device, vsBytecode);
                _inputLayout = new InputLayout(_device, vsBytecode, new[]
                {
                    new InputElement("POSITION", 0, Format.R32G32_Float, 0, 0),
                    new InputElement("TEXCOORD", 0, Format.R32G32_Float, 8, 0),
                });
            }
            using (var psBytecode = Compile("PSMain", "ps_4_0_level_9_3"))
                _pixelShader = new PixelShader(_device, psBytecode);

            // PHONE-HILLSHADE-PLAN.md (separate-overlay rewrite) Stage 1 - second compiled
            // pixel shader for the overlay path (RenderTranslucent below). Compiled once here
            // alongside the opaque PSMain, same as it, so both are ready for the lifetime of
            // this renderer regardless of which Render*/LoadTile* method a caller ends up using.
            using (var psTranslucentBytecode = Compile("PSMainTranslucent", "ps_4_0_level_9_3"))
                _pixelShaderTranslucent = new PixelShader(_device, psTranslucentBytecode);

            // A real fullscreen quad (2 triangles, 6 vertices) - see Hillshade.hlsl's VSMain
            // doc comment for why this replaces the usual SV_VertexID-only trick. UV origin
            // matches this codebase's raster convention (row 0 = top), same as every other
            // texture sample already in this project.
            float[] quad =
            {
                -1f,  1f,  0f, 0f,
                 1f,  1f,  1f, 0f,
                -1f, -1f,  0f, 1f,
                -1f, -1f,  0f, 1f,
                 1f,  1f,  1f, 0f,
                 1f, -1f,  1f, 1f,
            };
            using (var stream = DataStream.Create(quad, true, false))
                _quadVertexBuffer = new SharpDX.Direct3D11.Buffer(_device, stream, new BufferDescription
                {
                    SizeInBytes = quad.Length * sizeof(float),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.VertexBuffer,
                });

            _sampler = new SamplerState(_device, new SamplerStateDescription
            {
                Filter = Filter.MinMagMipPoint,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                MaximumLod = float.MaxValue,
            });

            _constantBuffer = new SharpDX.Direct3D11.Buffer(_device, Utilities.SizeOf<HillshadeConstants>(),
                ResourceUsage.Dynamic, BindFlags.ConstantBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);
        }

        private static ShaderBytecode Compile(string entryPoint, string profile)
        {
            CompilationResult result = ShaderBytecode.Compile(
                HillshadeShaderSource.Hlsl, entryPoint, profile, ShaderFlags.None, EffectFlags.None);
            if (result.HasErrors || result.Bytecode == null)
                throw new InvalidOperationException($"Hillshade.hlsl [{entryPoint}/{profile}] compile failed: {result.Message}");
            return result.Bytecode;
        }

        /// <summary>(Re)creates the two input textures for one tile. elevationRgba/vectorRgba
        /// are tightly-packed R,G,B,A byte order (matching Format.R8G8B8A8_UNorm) - see
        /// PixelConversion.cs for the SpriteImage/int[]-ARGB -> RGBA-bytes helpers every
        /// caller should go through rather than reordering channels ad hoc.</summary>
        public void LoadTile(int elevationWidth, int elevationHeight, byte[] elevationRgba,
                              int vectorWidth, int vectorHeight, byte[] vectorRgba)
        {
            DisposeTile();

            _elevationTexture = CreateImmutableTexture(elevationWidth, elevationHeight, elevationRgba);
            _elevationSrv = new ShaderResourceView(_device, _elevationTexture);

            _vectorTexture = CreateImmutableTexture(vectorWidth, vectorHeight, vectorRgba);
            _vectorSrv = new ShaderResourceView(_device, _vectorTexture);

            Constants = HillshadeConstants.Default(elevationWidth, elevationHeight);
        }

        /// <summary>PHONE-HILLSHADE-PLAN.md (separate-overlay rewrite) Stage 1 - loads ONLY the
        /// elevation texture, for use with RenderTranslucent below. The translucent shader path
        /// never samples VectorTex at all, so a caller using it (HillshadeBaker's per-elevation-
        /// tile shade pass, once Stage 2 lands) skips creating that second immutable texture
        /// entirely - real savings on top of not needing the vector tile's pixels in the first
        /// place, which is the actual isolation goal of this rewrite (hillshade code stops
        /// touching vector tile data anywhere in its call chain).</summary>
        public void LoadElevationOnly(int elevationWidth, int elevationHeight, byte[] elevationRgba)
        {
            DisposeTile();

            _elevationTexture = CreateImmutableTexture(elevationWidth, elevationHeight, elevationRgba);
            _elevationSrv = new ShaderResourceView(_device, _elevationTexture);

            Constants = HillshadeConstants.Default(elevationWidth, elevationHeight);
        }

        private Texture2D CreateImmutableTexture(int width, int height, byte[] rgba)
        {
            var description = new Texture2DDescription
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R8G8B8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Immutable,
                BindFlags = BindFlags.ShaderResource,
                CpuAccessFlags = CpuAccessFlags.None,
                OptionFlags = ResourceOptionFlags.None,
            };

            using (var stream = DataStream.Create(rgba, true, false))
            {
                var box = new DataBox(stream.DataPointer, width * 4, 0);
                return new Texture2D(_device, description, new[] { box });
            }
        }

        /// <summary>Draws the currently-loaded tile into `target` (viewport sized
        /// widthPx x heightPx). Updating Constants (e.g. SunDirection for live relighting)
        /// between calls and re-calling Render is the whole "no CPU recompute" mechanism -
        /// only the small constant buffer gets re-uploaded, both textures are untouched.</summary>
        public void Render(RenderTargetView target, int widthPx, int heightPx)
        {
            if (_elevationSrv == null || _vectorSrv == null)
                throw new InvalidOperationException("HillshadeRenderer.Render called before LoadTile.");

            DataStream cbStream;
            _context.MapSubresource(_constantBuffer, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None, out cbStream);
            using (cbStream) cbStream.Write(Constants);
            _context.UnmapSubresource(_constantBuffer, 0);

            _context.OutputMerger.SetRenderTargets(target);
            _context.Rasterizer.SetViewport(new Viewport(0, 0, widthPx, heightPx, 0f, 1f));

            _context.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
            _context.InputAssembler.InputLayout = _inputLayout;
            _context.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(_quadVertexBuffer, QuadVertexStride, 0));
            _context.VertexShader.Set(_vertexShader);
            _context.PixelShader.Set(_pixelShader);
            _context.PixelShader.SetConstantBuffer(0, _constantBuffer);
            _context.PixelShader.SetShaderResource(0, _elevationSrv);
            _context.PixelShader.SetShaderResource(1, _vectorSrv);
            _context.PixelShader.SetSampler(0, _sampler);

            _context.Draw(6, 0);
        }

        /// <summary>PHONE-HILLSHADE-PLAN.md (separate-overlay rewrite) Stage 1 - draws the
        /// currently-loaded elevation tile (LoadElevationOnly, not LoadTile) using the
        /// translucent shader, straight into `target` as a straight (non-premultiplied) alpha
        /// image the caller composites itself. Same Constants-then-Render "no CPU recompute"
        /// mechanism as Render above - only requires _elevationSrv (LoadTile's vector texture
        /// is neither required nor bound here; slot 1 is left unset since PSMainTranslucent
        /// never declares/samples VectorTex).</summary>
        public void RenderTranslucent(RenderTargetView target, int widthPx, int heightPx)
        {
            if (_elevationSrv == null)
                throw new InvalidOperationException("HillshadeRenderer.RenderTranslucent called before LoadElevationOnly.");

            DataStream cbStream;
            _context.MapSubresource(_constantBuffer, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None, out cbStream);
            using (cbStream) cbStream.Write(Constants);
            _context.UnmapSubresource(_constantBuffer, 0);

            _context.OutputMerger.SetRenderTargets(target);
            _context.Rasterizer.SetViewport(new Viewport(0, 0, widthPx, heightPx, 0f, 1f));

            _context.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
            _context.InputAssembler.InputLayout = _inputLayout;
            _context.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(_quadVertexBuffer, QuadVertexStride, 0));
            _context.VertexShader.Set(_vertexShader);
            _context.PixelShader.Set(_pixelShaderTranslucent);
            _context.PixelShader.SetConstantBuffer(0, _constantBuffer);
            _context.PixelShader.SetShaderResource(0, _elevationSrv);
            _context.PixelShader.SetSampler(0, _sampler);

            _context.Draw(6, 0);
        }

        private void DisposeTile()
        {
            _elevationSrv?.Dispose(); _elevationSrv = null;
            _elevationTexture?.Dispose(); _elevationTexture = null;
            _vectorSrv?.Dispose(); _vectorSrv = null;
            _vectorTexture?.Dispose(); _vectorTexture = null;
        }

        public void Dispose()
        {
            DisposeTile();
            _constantBuffer?.Dispose();
            _quadVertexBuffer?.Dispose();
            _inputLayout?.Dispose();
            _sampler?.Dispose();
            _pixelShader?.Dispose();
            _pixelShaderTranslucent?.Dispose();
            _vertexShader?.Dispose();
        }
    }
}
