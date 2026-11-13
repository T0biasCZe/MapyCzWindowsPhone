using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Windows.UI.Xaml.Controls;
using MapRender.D3D;
using AlphaMode = SharpDX.DXGI.AlphaMode;
using Device = SharpDX.Direct3D11.Device;

namespace MapyCzWpClientRT
{
    /// <summary>
    /// Phase P S6/S7 combined spike - real GPU compositing AND the real production shader,
    /// not toy stand-ins. This is deliberately not a throwaway shader: it hosts the actual
    /// <see cref="HillshadeRenderer"/> from MapRender.D3D (the exact class the desktop viewer
    /// uses), so a PASS here means the real Phase 4b renderer - not just some D3D triangle -
    /// compiles and draws on this device/feature-level, which is the thing Stage 5 of
    /// PHONE-APP-PLAN.md actually needs to know.
    ///
    /// The XAML/D3D bridge (<see cref="ISwapChainPanelNative"/>) is undocumented in managed
    /// wrappers - SharpDX doesn't ship it because it's a XAML interop detail, not a D3D one.
    /// This is the same recipe Microsoft's own "DirectX and XAML interop" samples use for
    /// WP8.1/Windows 8.1 SwapChainPanel; the GUID below is that documented interface's IID,
    /// not a guess.
    /// </summary>
    /// <summary>
    /// Indirection layer so a SharpDX load failure is CATCHABLE.
    ///
    /// Assembly loading happens at JIT time of whichever method first mentions a type, not at
    /// the point of the failing statement. When SpikePageRT held a <see cref="DirectXSpikeHost"/>
    /// field directly, JIT of the click handler itself needed SharpDX.DXGI/Direct3D11 - so the
    /// FileLoadException fired BEFORE the handler's own try/catch was ever entered, took the
    /// process down, and printed not one of the stage log lines. That is exactly how the
    /// "crashes with no output at all" symptom arose, and it made a hard-blocking platform
    /// finding look like a mystery.
    ///
    /// Every member here is NoInlining and keeps SharpDX types out of its SIGNATURE (host is
    /// passed as object). The caller's JIT therefore needs only this class; the failure moves
    /// inside the call, where an ordinary try/catch can report it.
    /// </summary>
    internal static class DirectXSpikeLauncher
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object TryCreate(SwapChainPanel panel, int pixelWidth, int pixelHeight, Action<string> log)
        {
            var host = new DirectXSpikeHost();
            host.Attach(panel, pixelWidth, pixelHeight, log);
            return host;
        }

        /// <summary>Same device/swapchain/panel plumbing as <see cref="TryCreate"/>, but draws a
        /// rotating lit cube instead of the hillshade tile - a more visually obvious "yes this is
        /// really animating and really 3D" follow-up once the plumbing itself was proven.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object TryCreateCube(SwapChainPanel panel, int pixelWidth, int pixelHeight, Action<string> log)
        {
            var host = new DirectXSpikeHost();
            host.AttachCube(panel, pixelWidth, pixelHeight, log);
            return host;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string DescribeAttach(object host, int pixelWidth, int pixelHeight)
        {
            var h = (DirectXSpikeHost)host;
            // NOTE: Attach() requests featureLevels = {9_3, 9_1} explicitly, so this will read
            // 9_3 on ANY driver that supports at least 9_3 - emulator (WARP) included, since the
            // array never gives it room to report higher. Reading 9_3 here is NOT evidence this
            // ran on real hardware rather than the emulator; it only confirms the device didn't
            // have to fall back to 9_1. Do not treat this line as an emulator-vs-device signal -
            // see PHONE-SPIKE-RESULTS.md's S6/S7 caveat for why an earlier version of this
            // message overstated that.
            return "feature level=" + h.ActualFeatureLevel + " " + pixelWidth + "x" + pixelHeight;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void RenderFrame(object host, double t)
        {
            ((DirectXSpikeHost)host).RenderFrame(t);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Dispose(object host)
        {
            var d = host as IDisposable;
            if (d != null) d.Dispose();
        }
    }

    internal sealed class DirectXSpikeHost : IDisposable
    {
        [ComImport]
        // WP8.1's own IID (see SwapChainPanelNativeIid's doc comment below for the header
        // citation) - this attribute is a SEPARATE copy of the GUID from that field, used by
        // the CLR's own implicit QueryInterface when Marshal.GetObjectForIUnknown's result is
        // cast to this type. Fixing only the field and missing this one is exactly how the
        // manual QueryInterface below succeeded (real pointer, hr=0) while the cast right after
        // it still threw InvalidCastException - two copies of the same GUID, one fixed.
        [Guid("F92F19D2-3ADE-45A6-A20C-F6F1EA90554B")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISwapChainPanelNative
        {
            void SetSwapChain(IntPtr swapChain);
        }

        private Device _device;
        private DeviceContext _context;
        private SwapChain1 _swapChain;
        private HillshadeRenderer _hillshade;
        private RotatingCubeRenderer _cube;
        private int _pixelWidth, _pixelHeight;

        public FeatureLevel ActualFeatureLevel { get; private set; }

        /// <summary>
        /// Creates the device (feature level 9_3 first, matching real WP8.1 hardware - see
        /// PHONE-APP-PLAN.md's warning that the emulator reaches 11 via WARP and would hide a
        /// real 9_3-only failure) and wires it to the panel via ISwapChainPanelNative. Shared by
        /// both <see cref="Attach"/> (hillshade content) and <see cref="AttachCube"/> (cube
        /// content) - this part is already proven working, no reason to duplicate it per mode.
        /// </summary>
        // Stage-by-stage logging, not just a try/catch around the whole method: if the real
        // failure turns out to be an access violation from bad COM interop rather than a normal
        // HRESULT exception, the CLR can't catch that at all (AccessViolationException is
        // uncatchable by ordinary try/catch since .NET 4 unless the method opts in with
        // [HandleProcessCorruptedStateExceptions]) - the process just dies. A log line already
        // written before that point is the only way to know which stage it reached.
        private void AttachDeviceAndPanel(SwapChainPanel panel, int pixelWidth, int pixelHeight, Action<string> log)
        {
            _pixelWidth = Math.Max(1, pixelWidth);
            _pixelHeight = Math.Max(1, pixelHeight);

            log("  ..creating Device (Hardware, BgraSupport, 9_3/9_1)");
            var featureLevels = new[] { FeatureLevel.Level_9_3, FeatureLevel.Level_9_1 };
            _device = new Device(DriverType.Hardware, DeviceCreationFlags.BgraSupport, featureLevels);
            ActualFeatureLevel = _device.FeatureLevel;
            _context = _device.ImmediateContext;
            log("  ..Device created, feature level=" + ActualFeatureLevel);

            log("  ..QI Device2 / Adapter / Factory2");
            using (var dxgiDevice = _device.QueryInterface<SharpDX.DXGI.Device2>())
            using (var adapter = dxgiDevice.Adapter)
            using (var factory = adapter.GetParent<Factory2>())
            {
                log("  ..creating SwapChain1 (CreateSwapChainForComposition), " + _pixelWidth + "x" + _pixelHeight);
                var desc = new SwapChainDescription1
                {
                    Width = _pixelWidth,
                    Height = _pixelHeight,
                    Format = Format.B8G8R8A8_UNorm,
                    Stereo = false,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = Usage.RenderTargetOutput,
                    BufferCount = 2,
                    Scaling = Scaling.Stretch,
                    SwapEffect = SwapEffect.FlipSequential,
                    // DXGI requires Premultiplied or Straight for a COMPOSITION swap chain
                    // (CreateSwapChainForComposition) - Ignore is only valid for the legacy
                    // hwnd/bitblt kind and throws E_INVALIDARG here.
                    AlphaMode = AlphaMode.Premultiplied,
                };
                _swapChain = new SwapChain1(factory, _device, ref desc);
                log("  ..SwapChain1 created");
            }

            log("  ..attaching to SwapChainPanel via ISwapChainPanelNative");
            AttachNativePanel(panel, _swapChain, log);
            log("  ..ISwapChainPanelNative.SetSwapChain returned");
        }

        /// <summary>Hillshade content mode - compiles the real Hillshade.hlsl at
        /// vs/ps_4_0_level_9_3 and loads a small synthetic tile (content doesn't matter for this
        /// spike - only "does it draw" does).</summary>
        public void Attach(SwapChainPanel panel, int pixelWidth, int pixelHeight, Action<string> log)
        {
            log = log ?? (_ => { });
            AttachDeviceAndPanel(panel, pixelWidth, pixelHeight, log);

            // Real production shader, real production class - see class doc comment.
            log("  ..compiling+creating HillshadeRenderer (real Hillshade.hlsl, runtime D3DCompiler)");
            _hillshade = new HillshadeRenderer(_device, _context);
            log("  ..HillshadeRenderer created (shader compiled OK)");

            log("  ..LoadTile (synthetic 16x16 pyramid - NOT flat, so shading actually responds to SunDirection)");
            // A UNIFORM tile (every texel identical) was the original mistake here: the Sobel
            // gradient is then zero everywhere, so the shader's output does not depend on
            // SunDirection at all - every animated frame comes out byte-identical. That looked
            // exactly like a frozen render loop and wasted a round trip figuring out it wasn't
            // one. A simple pyramid gives every pixel except the exact center a real, varying
            // gradient, so the rotating sun is actually visible.
            const int tile = 16;
            byte[] elevRgba = new byte[tile * tile * 4];
            byte[] vecRgba = new byte[tile * tile * 4];
            double center = (tile - 1) / 2.0;
            for (int y = 0; y < tile; y++)
            {
                for (int x = 0; x < tile; x++)
                {
                    int i = y * tile + x;
                    double dist = Math.Sqrt((x - center) * (x - center) + (y - center) * (y - center));
                    byte r = (byte)Math.Max(0, 200 - dist * 28); // R alone encodes plenty of range (see DecodeElevation)
                    elevRgba[i * 4 + 0] = r; elevRgba[i * 4 + 1] = 0; elevRgba[i * 4 + 2] = 0; elevRgba[i * 4 + 3] = 255;
                    vecRgba[i * 4 + 0] = 200; vecRgba[i * 4 + 1] = 220; vecRgba[i * 4 + 2] = 200; vecRgba[i * 4 + 3] = 255;
                }
            }
            _hillshade.LoadTile(tile, tile, elevRgba, tile, tile, vecRgba);
            log("  ..LoadTile returned - Attach() complete");
        }

        /// <summary>Cube content mode - see RotatingCubeRenderer. Same device/panel plumbing as
        /// <see cref="Attach"/>, different draw content.</summary>
        public void AttachCube(SwapChainPanel panel, int pixelWidth, int pixelHeight, Action<string> log)
        {
            log = log ?? (_ => { });
            AttachDeviceAndPanel(panel, pixelWidth, pixelHeight, log);

            log("  ..compiling+creating RotatingCubeRenderer (real vertex/index buffers + depth buffer)");
            _cube = new RotatingCubeRenderer(_device, _context);
            log("  ..RotatingCubeRenderer created (shader compiled OK) - AttachCube() complete");
        }

        // Type.GUID isn't exposed on this restricted WinRT/Store reference-assembly profile
        // (no COM-interop reflection surface there), so the IID is a literal here rather than
        // read off the [Guid] attribute - same value either way.
        //
        // WP8.1 HAS ITS OWN DISTINCT IID for ISwapChainPanelNative, different from the Windows
        // 8.1 desktop / Windows 10 UWP interface of the same name. Confirmed against the actual
        // WP8.1 SDK header (not memory, not a guess):
        //   "C:\Program Files (x86)\Windows Phone Kits\8.1\Include\windows.ui.xaml.media.dxinterop.h"
        //   MIDL_INTERFACE("F92F19D2-3ADE-45A6-A20C-F6F1EA90554B") ISwapChainPanelNative
        // The desktop/UWP GUID (63AAD0B8-7C24-40FF-85A8-640D944CC325, from the Windows 10 SDK's
        // copy of the same-named header) was tried first and QueryInterface cleanly returned
        // E_NOINTERFACE (0x80004002) - not a crash, just the wrong IID for this platform.
        private static readonly Guid SwapChainPanelNativeIid = new Guid("F92F19D2-3ADE-45A6-A20C-F6F1EA90554B");

        private static void AttachNativePanel(SwapChainPanel panel, SwapChain1 swapChain, Action<string> log)
        {
            log("    ..GetIUnknownForObject(panel)");
            IntPtr panelUnknown = Marshal.GetIUnknownForObject(panel);
            log("    ..got panel IUnknown=0x" + panelUnknown.ToString("X"));
            try
            {
                Guid iid = SwapChainPanelNativeIid;
                IntPtr nativePtr;
                log("    ..QueryInterface for ISwapChainPanelNative");
                int hr = Marshal.QueryInterface(panelUnknown, ref iid, out nativePtr);
                log("    ..QueryInterface returned hr=0x" + hr.ToString("X8") + " ptr=0x" + nativePtr.ToString("X"));
                if (hr != 0 || nativePtr == IntPtr.Zero)
                    throw new InvalidOperationException("QueryInterface for ISwapChainPanelNative failed, hr=0x" + hr.ToString("X8"));
                try
                {
                    log("    ..GetObjectForIUnknown + cast to ISwapChainPanelNative");
                    var native = (ISwapChainPanelNative)Marshal.GetObjectForIUnknown(nativePtr);
                    log("    ..calling SetSwapChain(0x" + swapChain.NativePointer.ToString("X") + ")");
                    native.SetSwapChain(swapChain.NativePointer);
                    log("    ..SetSwapChain call returned normally");
                }
                finally { Marshal.Release(nativePtr); }
            }
            finally { Marshal.Release(panelUnknown); }
        }

        /// <summary>Draws one frame - call from a CompositionTarget.Rendering handler (or once,
        /// for a static check) and Present. In hillshade mode, rotates SunDirection a little
        /// each call purely so a human watching the panel can see it's actually re-rendering,
        /// not a frozen frame; in cube mode, RotatingCubeRenderer drives its own rotation
        /// directly off <paramref name="t"/>.</summary>
        public void RenderFrame(double t)
        {
            if (_hillshade == null && _cube == null) return;

            using (var backBuffer = _swapChain.GetBackBuffer<Texture2D>(0))
            using (var rtv = new RenderTargetView(_device, backBuffer))
            {
                _context.ClearRenderTargetView(rtv, new Color4(0.1f, 0.1f, 0.15f, 1f));

                if (_hillshade != null)
                {
                    var c = _hillshade.Constants;
                    float angle = (float)(t % (Math.PI * 2));
                    c.SunDirection = new Vector3((float)Math.Cos(angle) * 0.5f, (float)Math.Sin(angle) * 0.5f, 0.8f);
                    _hillshade.Constants = c;
                    _hillshade.Render(rtv, _pixelWidth, _pixelHeight);
                }
                else
                {
                    _cube.Render(rtv, _pixelWidth, _pixelHeight, t);
                }
            }
            _swapChain.Present(1, PresentFlags.None);
        }

        public void Dispose()
        {
            _hillshade?.Dispose();
            _cube?.Dispose();
            _swapChain?.Dispose();
            _context?.Dispose();
            _device?.Dispose();
        }
    }
}
