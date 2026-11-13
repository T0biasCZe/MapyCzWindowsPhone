using System;
using System.Runtime.CompilerServices;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using MapRender.D3D;
using Device = SharpDX.Direct3D11.Device;
using Format = SharpDX.DXGI.Format;

namespace MapyCzWpClientRT.Modules.Renderer
{
    /// <summary>
    /// PHONE-HILLSHADE-PLAN.md Stage 2 - owns the D3D11 Device/DeviceContext and the real
    /// production MapRender.D3D.HillshadeRenderer for the app's whole lifetime.
    ///
    /// STATIC, never disposed, and that is deliberate - same reasoning, and same crash if
    /// gotten wrong, as RendererModule's static _gpuHost and LabelModule's static
    /// _sharedRasterizer (see their doc comments for the full story): a new MapPage
    /// navigation would otherwise build a new instance while the old one's SharpDX COM
    /// wrappers were left for the GC's per-object finalizers to release in an arbitrary,
    /// interop-unsafe order - the exact 0xC0000005 access violation this session already
    /// root-caused and fixed twice elsewhere in this module.
    ///
    /// Deliberately its OWN Device, not a share of D2DDeviceHost.Device: this class issues raw
    /// ImmediateContext draws (VS/PS/input-assembler pipeline state), while D2DDeviceHost's
    /// device is driven through a Direct2D DeviceContext instead. Both APIs CAN interop on one
    /// device in principle, but that is real, unproven risk on this exact hardware/driver
    /// combination - two lightweight offscreen devices is a small, known cost next to it.
    /// </summary>
    internal static class HillshadeGpuHost
    {
        /// <summary>Exactly one hillshade draw+readback in flight at a time - a normal tile
        /// render's hillshade pass (RenderTileAsync) and a rotation-triggered reshade batch can
        /// otherwise both reach HillshadeRenderer concurrently, and neither the D3D11
        /// ImmediateContext nor HillshadeRenderer's own single-tile LoadTile/Render state is
        /// safe for that. Same role as D2DDeviceHost.Gate.</summary>
        public static readonly object Gate = new object();

        /// <summary>Upper bound on HillshadeBaker's per-elevation-tile output resolution (see
        /// HillshadeBaker.PickOutputSizePx) - one offscreen buffer sized for the worst case and
        /// reused for every shade call regardless of which elevation tile/zoom is being shaded,
        /// exactly like D2DDeviceHost's own fixed-buffer-plus-sub-region approach (see that
        /// class's Design §4 doc comment). Allocating a fresh RenderTarget/staging Texture2D on
        /// every single call (the very first version of this class did, mirroring
        /// MainWindow.xaml.cs's RenderHillshadeToPixels too literally) is real GPU driver
        /// overhead that adds up across dozens of tiles - this is what made hillshade visibly
        /// slow down both the initial load and rotation reshading, back when this class fed the
        /// original per-DISPLAY-tile baked-in port (512 = 256 base tile size * 2.0, the largest
        /// of PHONE-TILE-SCALE-PLAN.md's three render-scale levels, at the time). The value
        /// happens to still be the right ceiling for the separate-overlay rewrite's own coarser
        /// per-elevation-tile output sizes (128/256/512px) - kept as-is rather than re-derived,
        /// since it already covers the largest output PickOutputSizePx ever asks for.</summary>
        public const int MaxTileSizePx = 512;

        private static Device _device;
        private static HillshadeRenderer _renderer;
        private static Texture2D _renderTarget;
        private static RenderTargetView _renderTargetView;
        private static Texture2D _stagingTexture;
        private static bool _initAttempted;
        private static readonly object _initLock = new object();

        /// <summary>Valid whenever GetOrCreateRenderer() has returned non-null at least once -
        /// callers (HillshadeBaker's offscreen render-target/staging-texture readback) always
        /// call GetOrCreateRenderer() first and only read this after confirming that succeeded,
        /// so there's no ordering race to guard here.</summary>
        public static Device Device { get { return _device; } }
        public static Texture2D RenderTarget { get { return _renderTarget; } }
        public static RenderTargetView RenderTargetView { get { return _renderTargetView; } }
        public static Texture2D StagingTexture { get { return _stagingTexture; } }

        /// <summary>Same JIT-isolation discipline as RendererModule.GetOrCreateGpuHost/
        /// D2DDeviceHost.Create - callers must invoke this only from a method marked
        /// [MethodImpl(NoInlining)] with no SharpDX type in ITS OWN signature. Attempted once
        /// per app session; a real device-creation or shader-compile failure is not transient,
        /// so this falls back to "no hillshade this session" rather than retrying per tile.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static HillshadeRenderer GetOrCreateRenderer()
        {
            lock (_initLock)
            {
                if (_initAttempted) return _renderer;
                _initAttempted = true;
                try
                {
                    // Hardware/BgraSupport/9_3-then-9_1 - identical to D2DDeviceHost.Create and
                    // to DirectXSpikeLauncher's own device creation, which is what PHONE-
                    // SPIKE-RESULTS.md's S6/S7 run already proved works for this exact
                    // HillshadeRenderer class on real Lumia 1020 hardware.
                    var featureLevels = new[] { FeatureLevel.Level_9_3, FeatureLevel.Level_9_1 };
                    _device = new Device(DriverType.Hardware, DeviceCreationFlags.BgraSupport, featureLevels);
                    _renderer = new HillshadeRenderer(_device, _device.ImmediateContext);

                    var rtDesc = new Texture2DDescription
                    {
                        Width = MaxTileSizePx,
                        Height = MaxTileSizePx,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.R8G8B8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.RenderTarget,
                        CpuAccessFlags = CpuAccessFlags.None,
                        OptionFlags = ResourceOptionFlags.None,
                    };
                    _renderTarget = new Texture2D(_device, rtDesc);
                    _renderTargetView = new RenderTargetView(_device, _renderTarget);

                    var stagingDesc = rtDesc;
                    stagingDesc.Usage = ResourceUsage.Staging;
                    stagingDesc.BindFlags = BindFlags.None;
                    stagingDesc.CpuAccessFlags = CpuAccessFlags.Read;
                    _stagingTexture = new Texture2D(_device, stagingDesc);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("HillshadeGpuHost init failed, hillshade disabled this session: " + ex);
                    _renderer = null;
                    _device = null;
                }
                return _renderer;
            }
        }
    }
}
