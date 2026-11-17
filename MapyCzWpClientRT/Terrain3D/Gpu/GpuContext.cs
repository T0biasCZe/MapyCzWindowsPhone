using System;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;

namespace MapyCzWpClientRT.Terrain3D.Gpu
{
    /// <summary>
    /// What every layer shares: the device and context, the pipeline states a layer picks from (depth, blend,
    /// samplers), the frame constant buffer and the small helpers for buffers, shaders and textures. Layers set
    /// every state they need themselves and never rely on what the previous layer left bound.
    /// All calls are on the UI thread.
    /// </summary>
    internal sealed class GpuContext : IDisposable
    {
        /// <summary>The largest quad count any layer draws from <see cref="QuadIndexBuffer"/> (text 4000, lines 12000, POIs 500, markers 1000).</summary>
        public const int SharedQuadCapacity = 12000;

        public readonly Device Device;
        public readonly DeviceContext Context;

        public readonly RasterizerState Rasterizer;
        /// <summary>Depth test and write: opaque things (terrain, 3D models).</summary>
        public readonly DepthStencilState DepthWrite;
        /// <summary>Depth test, no write: transparent things that a ridge must hide but that must not punch holes.</summary>
        public readonly DepthStencilState DepthNoWrite;
        /// <summary>No depth at all: screen-space text, and everything when looking straight down.</summary>
        public readonly DepthStencilState DepthOff;
        /// <summary>Like DepthWrite / DepthNoWrite, and marks the stencil (reference 1) wherever it draws: the 3D models.</summary>
        public readonly DepthStencilState ModelWrite, ModelNoWrite;
        /// <summary>No depth; draws only where the stencil is NOT 1 (reference 1), i.e. not over a 3D model: the screen-space text.</summary>
        public readonly DepthStencilState TextMasked;
        /// <summary>Straight alpha (POI icons, lines).</summary>
        public readonly BlendState AlphaBlend;
        /// <summary>Premultiplied alpha (Direct2D label textures, glyph atlas).</summary>
        public readonly BlendState PremultipliedBlend;
        public readonly SamplerState LinearClamp;
        /// <summary>4x anisotropic: map textures seen at grazing angles.</summary>
        public readonly SamplerState Anisotropic;
        /// <summary>Register b0 of both shader stages.</summary>
        public readonly SharpDX.Direct3D11.Buffer FrameBuffer;
        /// <summary>One static index buffer for any "N independent quads" vertex buffer: 0,1,2 0,2,3 per quad.</summary>
        public readonly SharpDX.Direct3D11.Buffer QuadIndexBuffer;

        public GpuContext(Device device, DeviceContext context)
        {
            Device = device;
            Context = context;

            FrameBuffer = new SharpDX.Direct3D11.Buffer(device, Utilities.SizeOf<FrameConstants>(),
                ResourceUsage.Dynamic, BindFlags.ConstantBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);

            // Culling off: terrain is only ever seen from above, so back-face culling would save almost
            // nothing, and one wrong winding assumption would silently make the whole thing invisible.
            Rasterizer = new RasterizerState(device, new RasterizerStateDescription
            {
                CullMode = CullMode.None,
                FillMode = FillMode.Solid,
                IsDepthClipEnabled = true,
            });

            DepthWrite = CreateDepthState(DepthWriteMask.All, true);
            DepthNoWrite = CreateDepthState(DepthWriteMask.Zero, true);
            DepthOff = CreateDepthState(DepthWriteMask.Zero, false);
            ModelWrite = CreateDepthState(DepthWriteMask.All, true, StencilOperation.Replace, Comparison.Always);
            ModelNoWrite = CreateDepthState(DepthWriteMask.Zero, true, StencilOperation.Replace, Comparison.Always);
            TextMasked = CreateDepthState(DepthWriteMask.Zero, false, StencilOperation.Keep, Comparison.NotEqual);

            BlendStateDescription blend = BlendStateDescription.Default();
            blend.RenderTarget[0].IsBlendEnabled = true;
            blend.RenderTarget[0].SourceBlend = BlendOption.SourceAlpha;
            blend.RenderTarget[0].DestinationBlend = BlendOption.InverseSourceAlpha;
            blend.RenderTarget[0].BlendOperation = BlendOperation.Add;
            blend.RenderTarget[0].SourceAlphaBlend = BlendOption.One;
            blend.RenderTarget[0].DestinationAlphaBlend = BlendOption.InverseSourceAlpha;
            blend.RenderTarget[0].AlphaBlendOperation = BlendOperation.Add;
            blend.RenderTarget[0].RenderTargetWriteMask = ColorWriteMaskFlags.All;
            AlphaBlend = new BlendState(device, blend);

            // Direct2D label textures are premultiplied: colour is already scaled by alpha, so the source
            // factor is One. SourceAlpha on them would darken the halo edges.
            blend.RenderTarget[0].SourceBlend = BlendOption.One;
            PremultipliedBlend = new BlendState(device, blend);

            LinearClamp = new SamplerState(device, new SamplerStateDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                MaximumLod = float.MaxValue,
            });

            // Terrain is seen at grazing angles, where plain trilinear smears the map into mush a short way
            // out. 4x anisotropic is within the 9_3 limit and keeps roads readable.
            Anisotropic = new SamplerState(device, new SamplerStateDescription
            {
                Filter = Filter.Anisotropic,
                MaximumAnisotropy = 4,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                MaximumLod = float.MaxValue,
            });

            var quadIndices = new ushort[SharedQuadCapacity * 6];
            for (int q = 0; q < SharedQuadCapacity; q++)
            {
                ushort b = (ushort)(q * 4);
                quadIndices[q * 6 + 0] = b; quadIndices[q * 6 + 1] = (ushort)(b + 1); quadIndices[q * 6 + 2] = (ushort)(b + 2);
                quadIndices[q * 6 + 3] = b; quadIndices[q * 6 + 4] = (ushort)(b + 2); quadIndices[q * 6 + 5] = (ushort)(b + 3);
            }
            QuadIndexBuffer = CreateImmutable(quadIndices, BindFlags.IndexBuffer);
        }

        private DepthStencilState CreateDepthState(DepthWriteMask writeMask, bool enabled)
        {
            return CreateDepthState(writeMask, enabled, StencilOperation.Keep, Comparison.Always);
        }

        private DepthStencilState CreateDepthState(DepthWriteMask writeMask, bool enabled, StencilOperation onPass, Comparison stencilTest)
        {
            bool stencil = onPass != StencilOperation.Keep || stencilTest != Comparison.Always;
            var keep = new DepthStencilOperationDescription
            {
                FailOperation = StencilOperation.Keep,
                DepthFailOperation = StencilOperation.Keep,
                PassOperation = onPass,
                Comparison = stencilTest,
            };
            return new DepthStencilState(Device, new DepthStencilStateDescription
            {
                IsDepthEnabled = enabled,
                DepthWriteMask = writeMask,
                DepthComparison = enabled ? Comparison.LessEqual : Comparison.Always,
                IsStencilEnabled = stencil,
                StencilReadMask = 0xFF,
                StencilWriteMask = 0xFF,
                FrontFace = keep,
                BackFace = keep,
            });
        }

        // ---- buffers ----

        public SharpDX.Direct3D11.Buffer CreateImmutable<T>(T[] data, BindFlags bind) where T : struct
        {
            using (var stream = DataStream.Create(data, true, false))
                return new SharpDX.Direct3D11.Buffer(Device, stream, new BufferDescription
                {
                    SizeInBytes = data.Length * Utilities.SizeOf<T>(),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = bind,
                });
        }

        /// <summary>A vertex buffer the CPU rewrites (whole, discarding) whenever its content changes.</summary>
        public SharpDX.Direct3D11.Buffer CreateDynamicVertexBuffer(int sizeInBytes)
        {
            return new SharpDX.Direct3D11.Buffer(Device, sizeInBytes,
                ResourceUsage.Dynamic, BindFlags.VertexBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);
        }

        /// <summary>Rewrites a dynamic buffer with the first <paramref name="floatCount"/> floats of <paramref name="data"/>.</summary>
        public void WriteDynamic(SharpDX.Direct3D11.Buffer buffer, float[] data, int floatCount)
        {
            DataStream stream;
            Context.MapSubresource(buffer, MapMode.WriteDiscard, MapFlags.None, out stream);
            using (stream) stream.WriteRange(data, 0, floatCount);
            Context.UnmapSubresource(buffer, 0);
        }

        /// <summary>Writes the frame constants and binds them to slot 0 of both stages.</summary>
        public void BindFrameConstants(ref FrameConstants constants)
        {
            DataStream stream;
            Context.MapSubresource(FrameBuffer, MapMode.WriteDiscard, MapFlags.None, out stream);
            using (stream) stream.Write(constants);
            Context.UnmapSubresource(FrameBuffer, 0);
            Context.VertexShader.SetConstantBuffer(0, FrameBuffer);
            Context.PixelShader.SetConstantBuffer(0, FrameBuffer);
        }

        // ---- shaders ----

        public VertexShader CreateVertexShader(string layerSource, string entryPoint, InputElement[] elements, out InputLayout layout)
        {
            using (var bytecode = ShaderLibrary.Compile(layerSource, entryPoint, ShaderLibrary.VertexProfile))
            {
                layout = new InputLayout(Device, bytecode, elements);
                return new VertexShader(Device, bytecode);
            }
        }

        public PixelShader CreatePixelShader(string layerSource, string entryPoint)
        {
            using (var bytecode = ShaderLibrary.Compile(layerSource, entryPoint, ShaderLibrary.PixelProfile))
                return new PixelShader(Device, bytecode);
        }

        // ---- textures ----

        /// <summary>An immutable RGBA texture from 0xAARRGGBB pixels (straight alpha), one mip level.</summary>
        public Texture2D CreateTextureFromArgb(int width, int height, int[] argbPixels)
        {
            var rgba = new byte[width * height * 4];
            for (int i = 0; i < argbPixels.Length; i++)
            {
                int p = argbPixels[i];
                rgba[i * 4 + 0] = (byte)((p >> 16) & 0xFF);
                rgba[i * 4 + 1] = (byte)((p >> 8) & 0xFF);
                rgba[i * 4 + 2] = (byte)(p & 0xFF);
                rgba[i * 4 + 3] = (byte)((p >> 24) & 0xFF);
            }
            using (var stream = DataStream.Create(rgba, true, false))
                return new Texture2D(Device, new Texture2DDescription
                {
                    Width = width,
                    Height = height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R8G8B8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource,
                }, new[] { new DataBox(stream.DataPointer, width * 4, 0) });
        }

        /// <summary>An immutable BGRA texture with a ready-made mip chain (the map tiles).</summary>
        public Texture2D CreateMippedTexture(TerrainTexture tex)
        {
            var streams = new System.Collections.Generic.List<DataStream>();
            try
            {
                var boxes = new DataBox[tex.Levels.Length];
                for (int level = 0; level < tex.Levels.Length; level++)
                {
                    var stream = DataStream.Create(tex.Levels[level], true, false);
                    streams.Add(stream);
                    boxes[level] = new DataBox(stream.DataPointer, Math.Max(1, tex.Width >> level) * 4, 0);
                }
                return new Texture2D(Device, new Texture2DDescription
                {
                    Width = tex.Width,
                    Height = tex.Height,
                    MipLevels = tex.Levels.Length,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource,
                }, boxes);
            }
            finally
            {
                foreach (var s in streams) s.Dispose();
            }
        }

        public void Dispose()
        {
            QuadIndexBuffer.Dispose();
            Anisotropic.Dispose();
            LinearClamp.Dispose();
            PremultipliedBlend.Dispose();
            AlphaBlend.Dispose();
            DepthOff.Dispose();
            ModelWrite.Dispose(); ModelNoWrite.Dispose(); TextMasked.Dispose();
            DepthNoWrite.Dispose();
            DepthWrite.Dispose();
            Rasterizer.Dispose();
            FrameBuffer.Dispose();
        }
    }
}
