using System;
using SharpDX.Direct2D1;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using Device = SharpDX.Direct3D11.Device;
// SharpDX.Direct2D1 and SharpDX.Direct3D11 both declare a "DeviceContext" type - alias the
// D2D one explicitly rather than relying on an unqualified name (CS0104 ambiguous reference).
using D2DDeviceContext = SharpDX.Direct2D1.DeviceContext;

namespace MapRender.D3D.Tiles
{
    /// <summary>
    /// Owns the D3D11 device, one reusable offscreen render-target texture + staging texture
    /// (sized once, at TileRenderer's bufSize = OutputSize + 2*Margin, and reused for every
    /// tile - allocating fresh GPU textures per tile would be its own real cost), and the
    /// ID2D1Device/DeviceContext/target Bitmap1 built from them - PHONE-GPU-RENDERER-PLAN.md
    /// Stage 2. Device-creation code lifted from D2DTileSpike.cs's proven Stage 0 spike
    /// (same feature-level request, same BgraSupport flag, same B8G8R8A8_UNorm/Premultiplied
    /// target format) - see that file's doc comment for why this is real-hardware-proven, not
    /// just emulator-proven.
    ///
    /// Placed here in MapRender.D3D (not MapyCzWpClientRT/Platform as the plan's first draft
    /// sketched) rather than under a phone-specific folder: unlike DirectXSpike.cs's
    /// SwapChainPanel/ISwapChainPanelNative interop, offscreen render-to-texture-plus-readback
    /// needs nothing WinRT/XAML-specific at all, so it costs nothing to keep it portable and
    /// consumable by MapRender.TestApp/Br4Decoder too (a real benefit: either could gain a
    /// GPU-sink A/B test command with no phone dependency). Only actual on-screen presentation
    /// (Stage 4's SwapChainPanel work) is genuinely per-platform.
    ///
    /// One instance is meant to live for the app's lifetime (or at least across many tile
    /// renders) and be shared by every D2DTileSink - see <see cref="Gate"/>.
    /// </summary>
    internal sealed class D2DDeviceHost : IDisposable
    {
        public readonly Device Device;
        public readonly Texture2D RenderTargetTexture;
        public readonly Texture2D StagingTexture;
        public readonly Factory1 Factory;
        public readonly SharpDX.Direct2D1.Device D2DDevice;
        public readonly D2DDeviceContext Context;
        public readonly Bitmap1 TargetBitmap;
        public readonly D2DResourceCache ResourceCache;
        public readonly int BufSize;
        public readonly string FeatureLevelName;

        /// <summary>ID2D1DeviceContext is not thread-safe, and this host's render target/
        /// staging texture are reused (not per-tile), so exactly one tile's draw+readback may
        /// be in flight at a time - see D2DTileSink's constructor/Finish, which hold this for
        /// the sink's whole lifetime. A real per-thread-context split is Stage 3's job if
        /// measurement shows the single GPU thread is the bottleneck (see the plan's Threading
        /// section) - this is the simple, correct-first interim.</summary>
        public readonly object Gate = new object();

        private D2DDeviceHost(Device device, Texture2D renderTargetTexture, Texture2D stagingTexture,
            Factory1 factory, SharpDX.Direct2D1.Device d2dDevice, D2DDeviceContext context, Bitmap1 targetBitmap,
            int bufSize, string featureLevelName)
        {
            Device = device;
            RenderTargetTexture = renderTargetTexture;
            StagingTexture = stagingTexture;
            Factory = factory;
            D2DDevice = d2dDevice;
            Context = context;
            TargetBitmap = targetBitmap;
            BufSize = bufSize;
            FeatureLevelName = featureLevelName;
            ResourceCache = new D2DResourceCache(context, factory);
            Context.Target = targetBitmap;
        }

        /// <summary>Same JIT-isolation discipline as DirectXSpikeLauncher/D2DTileSpikeLauncher
        /// (see their doc comments): callers must invoke this only from a method marked
        /// [MethodImpl(NoInlining)] with no SharpDX type in ITS OWN signature, so a SharpDX
        /// load failure on a real device surfaces as a catchable exception in that caller's
        /// try/catch rather than a hard crash before any catch is entered. This method itself
        /// is safe to call directly since its own signature already carries SharpDX types (the
        /// caller has already crossed that boundary deliberately).</summary>
        public static D2DDeviceHost Create(int bufSize)
        {
            var featureLevels = new[] { SharpDX.Direct3D.FeatureLevel.Level_9_3, SharpDX.Direct3D.FeatureLevel.Level_9_1 };
            var device = new Device(DriverType.Hardware, DeviceCreationFlags.BgraSupport, featureLevels);
            string featureLevel = device.FeatureLevel.ToString();

            var texDesc = new Texture2DDescription
            {
                Width = bufSize,
                Height = bufSize,
                MipLevels = 1,
                ArraySize = 1,
                Format = SharpDX.DXGI.Format.B8G8R8A8_UNorm,
                SampleDescription = new SharpDX.DXGI.SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget,
                CpuAccessFlags = CpuAccessFlags.None,
                OptionFlags = ResourceOptionFlags.None,
            };
            var renderTargetTexture = new Texture2D(device, texDesc);

            var stagingDesc = texDesc;
            stagingDesc.Usage = ResourceUsage.Staging;
            stagingDesc.BindFlags = BindFlags.None;
            stagingDesc.CpuAccessFlags = CpuAccessFlags.Read;
            var stagingTexture = new Texture2D(device, stagingDesc);

            Factory1 factory;
            SharpDX.Direct2D1.Device d2dDevice;
            using (var dxgiDevice = device.QueryInterface<SharpDX.DXGI.Device>())
            {
                factory = new Factory1(FactoryType.SingleThreaded);
                d2dDevice = new SharpDX.Direct2D1.Device(factory, dxgiDevice);
            }
            var context = new D2DDeviceContext(d2dDevice, DeviceContextOptions.None);

            Bitmap1 targetBitmap;
            using (var surface = renderTargetTexture.QueryInterface<SharpDX.DXGI.Surface>())
            {
                var bp = new BitmapProperties1(
                    new PixelFormat(SharpDX.DXGI.Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
                    96, 96,
                    BitmapOptions.Target | BitmapOptions.CannotDraw);
                targetBitmap = new Bitmap1(context, surface, bp);
            }

            return new D2DDeviceHost(device, renderTargetTexture, stagingTexture, factory, d2dDevice, context, targetBitmap, bufSize, featureLevel);
        }

        public void Dispose()
        {
            // Same disposal order as D2DTileSpikeWorker's finally block - not strictly required
            // by COM ref-counting, but keeps this consistent with the rest of the project's GPU
            // teardown discipline.
            ResourceCache.Dispose();
            TargetBitmap.Dispose();
            Context.Dispose();
            D2DDevice.Dispose();
            Factory.Dispose();
            StagingTexture.Dispose();
            RenderTargetTexture.Dispose();
            Device.Dispose();
        }
    }
}
