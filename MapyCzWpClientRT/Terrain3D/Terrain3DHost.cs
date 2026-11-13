using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Windows.UI.Xaml.Controls;
using AlphaMode = SharpDX.DXGI.AlphaMode;
using Device = SharpDX.Direct3D11.Device;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>
    /// Indirection layer so a SharpDX load failure is CATCHABLE - the same pattern, for the same
    /// reason, as DirectXSpikeLauncher (read its doc comment): assemblies load at JIT time of
    /// whichever method first mentions a type, so a page that held a Terrain3DHost field would
    /// die before its own try/catch ran. Every member here is NoInlining and keeps SharpDX types
    /// out of its signature (the host travels as object).
    /// </summary>
    internal static class Terrain3DLauncher
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object TryCreate(SwapChainPanel panel, int pixelWidth, int pixelHeight, Action<string> log)
        {
            var host = new Terrain3DHost();
            host.Attach(panel, pixelWidth, pixelHeight, log);
            return host;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void SetScene(object host, TerrainScene scene)
        {
            ((Terrain3DHost)host).SetScene(scene);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Resize(object host, int pixelWidth, int pixelHeight, float compositionScaleX, float compositionScaleY)
        {
            ((Terrain3DHost)host).Resize(pixelWidth, pixelHeight, compositionScaleX, compositionScaleY);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void RenderFrame(object host, TerrainCameraState camera, float exaggeration)
        {
            ((Terrain3DHost)host).RenderFrame(camera, exaggeration);
        }

        /// <summary>Tap in PHYSICAL pixels -> what it hit, or null.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static TerrainPickInfo Pick(object host, float xPx, float yPx, float paddingPx)
        {
            return ((Terrain3DHost)host).Pick(xPx, yPx, paddingPx);
        }

        /// <summary>Every target within the radius of a tap (PHYSICAL pixels), nearest first.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static System.Collections.Generic.List<TerrainPickInfo> PickAll(object host, float xPx, float yPx, float radiusPx)
        {
            return ((Terrain3DHost)host).PickAll(xPx, yPx, radiusPx);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void SetDrawOptions(object host, bool drape, bool placeNames, float curvature, bool shading)
        {
            ((Terrain3DHost)host).SetDrawOptions(drape, placeNames, curvature, shading);
        }

        /// <summary>The overlay data (markers, lines) the renderer draws; owned by the map control, so it survives the host being recreated.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void SetOverlays(object host, OverlayModel model)
        {
            ((Terrain3DHost)host).SetOverlays(model);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string TreeStats(object host)
        {
            return ((Terrain3DHost)host).TreeStats;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool IsBusy(object host)
        {
            return ((Terrain3DHost)host).Busy;
        }

        /// <summary>The map style changed: restart the map, labels and POIs with the selected style.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ReloadMap(object host)
        {
            ((Terrain3DHost)host).ReloadMap();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void SetUiScale(object host, float scale)
        {
            ((Terrain3DHost)host).SetUiScale(scale);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool IsLoaded(object host)
        {
            return ((Terrain3DHost)host).Loaded;
        }

        /// <summary>The page is redrawing from its slow idle timer: frame intervals are not frame cost.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void SetThrottled(object host, bool throttled)
        {
            ((Terrain3DHost)host).SetThrottled(throttled);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string LastPickReport(object host)
        {
            return ((Terrain3DHost)host).LastPickReport;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string Describe(object host)
        {
            var h = (Terrain3DHost)host;
            return "FL " + h.FeatureLevelName + "  " + h.TriangleCount + " tris  " + h.BillboardCount + " POI";
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Dispose(object host)
        {
            var d = host as IDisposable;
            if (d != null) d.Dispose();
        }
    }

    /// <summary>Device + composition swap chain + SwapChainPanel attach for the 3D terrain page.
    /// The device/swap-chain/ISwapChainPanelNative recipe is copied from DirectXSpikeHost (already
    /// proven on the real Lumia 1020, including WP8.1's own distinct IID) - it is deliberately
    /// NOT shared with it, so this page owns its own device and disposing it can never disturb
    /// the spike page or the map.</summary>
    internal sealed class Terrain3DHost : IDisposable
    {
        [ComImport]
        [Guid("F92F19D2-3ADE-45A6-A20C-F6F1EA90554B")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISwapChainPanelNative
        {
            void SetSwapChain(IntPtr swapChain);
        }

        private static readonly Guid SwapChainPanelNativeIid = new Guid("F92F19D2-3ADE-45A6-A20C-F6F1EA90554B");

        private Device _device;
        private DeviceContext _context;
        private SwapChain1 _swapChain;
        private TerrainRenderer _renderer;
        private int _pixelWidth, _pixelHeight;

        public string FeatureLevelName { get; private set; }
        public int TriangleCount { get { return _renderer != null ? _renderer.TriangleCount : 0; } }
        public int BillboardCount { get { return _renderer != null ? _renderer.BillboardCount : 0; } }

        public void Attach(SwapChainPanel panel, int pixelWidth, int pixelHeight, Action<string> log)
        {
            log = log ?? (_ => { });
            _pixelWidth = Math.Max(1, pixelWidth);
            _pixelHeight = Math.Max(1, pixelHeight);

            log("  ..creating Device (Hardware, BgraSupport, 9_3/9_1)");
            var featureLevels = new[] { FeatureLevel.Level_9_3, FeatureLevel.Level_9_1 };
            _device = new Device(DriverType.Hardware, DeviceCreationFlags.BgraSupport, featureLevels);
            FeatureLevelName = _device.FeatureLevel.ToString();
            _context = _device.ImmediateContext;
            log("  ..Device created, feature level=" + FeatureLevelName);

            using (var dxgiDevice = _device.QueryInterface<SharpDX.DXGI.Device2>())
            using (var adapter = dxgiDevice.Adapter)
            using (var factory = adapter.GetParent<Factory2>())
            {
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
                    AlphaMode = AlphaMode.Premultiplied,
                };
                _swapChain = new SwapChain1(factory, _device, ref desc);
            }
            log("  ..SwapChain1 created " + _pixelWidth + "x" + _pixelHeight);

            AttachNativePanel(panel, _swapChain);
            log("  ..attached to SwapChainPanel");

            // A SwapChainPanel shows ONE BUFFER PIXEL PER DIP unless told otherwise. The buffer
            // is created at physical resolution (DIP size x composition scale), so without this
            // inverse transform it was displayed at 2x, anchored top-left: only the top-left
            // quarter of every frame was on screen. Found on-device 2026-11-12 with GPU-drawn
            // calibration squares - the buffer's centre landed in the screen's bottom-right
            // corner - after tap targets turned out to sit a third of the screen away from the
            // icons. Same fix Microsoft's DirectX+XAML app template applies
            // (IDXGISwapChain2::SetMatrixTransform with 1/CompositionScale).
            float scaleX = panel.CompositionScaleX > 0 ? panel.CompositionScaleX : 1f;
            float scaleY = panel.CompositionScaleY > 0 ? panel.CompositionScaleY : 1f;
            using (var swapChain2 = _swapChain.QueryInterface<SwapChain2>())
                swapChain2.MatrixTransform = new SharpDX.Mathematics.Interop.RawMatrix3x2(1f / scaleX, 0f, 0f, 1f / scaleY, 0f, 0f);
            log("  ..swap chain inverse scale set (1/" + scaleX + ", 1/" + scaleY + ")");

            log("  ..compiling terrain + billboard shaders");
            _renderer = new TerrainRenderer(_device, _context);
            log("  ..TerrainRenderer ready");
        }

        private static void AttachNativePanel(SwapChainPanel panel, SwapChain1 swapChain)
        {
            IntPtr panelUnknown = Marshal.GetIUnknownForObject(panel);
            try
            {
                Guid iid = SwapChainPanelNativeIid;
                IntPtr nativePtr;
                int hr = Marshal.QueryInterface(panelUnknown, ref iid, out nativePtr);
                if (hr != 0 || nativePtr == IntPtr.Zero)
                    throw new InvalidOperationException("QueryInterface for ISwapChainPanelNative failed, hr=0x" + hr.ToString("X8"));
                try
                {
                    var native = (ISwapChainPanelNative)Marshal.GetObjectForIUnknown(nativePtr);
                    native.SetSwapChain(swapChain.NativePointer);
                }
                finally { Marshal.Release(nativePtr); }
            }
            finally { Marshal.Release(panelUnknown); }
        }

        /// <summary>The panel changed size: resize the swap chain's buffers in place (device, renderer and everything loaded stay). The back buffer
        /// view is made and released every frame, and the depth buffer follows the size by itself, so nothing else holds on to the old size.</summary>
        public void Resize(int pixelWidth, int pixelHeight, float compositionScaleX, float compositionScaleY)
        {
            pixelWidth = Math.Max(1, pixelWidth);
            pixelHeight = Math.Max(1, pixelHeight);
            _context.ClearState();
            _context.Flush();
            _swapChain.ResizeBuffers(0, pixelWidth, pixelHeight, Format.Unknown, SwapChainFlags.None);
            _pixelWidth = pixelWidth;
            _pixelHeight = pixelHeight;
            float sx = compositionScaleX > 0 ? compositionScaleX : 1f, sy = compositionScaleY > 0 ? compositionScaleY : 1f;
            using (var swapChain2 = _swapChain.QueryInterface<SwapChain2>())
                swapChain2.MatrixTransform = new SharpDX.Mathematics.Interop.RawMatrix3x2(1f / sx, 0f, 0f, 1f / sy, 0f, 0f);
        }

        public void SetScene(TerrainScene scene)
        {
            _renderer.SetScene(scene);
        }

        public void SetDrawOptions(bool drape, bool placeNames, float curvature, bool shading)
        {
            if (_renderer == null) return;
            _renderer.DrapeEnabled = drape;
            _renderer.PlaceNamesEnabled = placeNames;
            _renderer.Curvature = curvature;
            _renderer.ShadingEnabled = shading;
        }

        public void SetOverlays(OverlayModel model) { if (_renderer != null) _renderer.Overlays = model; }

        public string TreeStats { get { return _renderer != null ? _renderer.TreeStats : ""; } }

        /// <summary>Last frame changed or is about to change the picture (uploads, queued loads).</summary>
        public bool Busy { get { return _renderer != null && _renderer.Busy; } }

        public bool Loaded { get { return _renderer != null && _renderer.FirstLoadDone; } }

        public void SetUiScale(float scale) { if (_renderer != null) _renderer.UiScale = scale; }

        public void ReloadMap() { if (_renderer != null) _renderer.ReloadMap(); }

        public void SetThrottled(bool throttled) { if (_renderer != null) _renderer.Throttled = throttled; }

        public string LastPickReport { get { return _renderer != null ? _renderer.LastPickReport : null; } }

        public TerrainPickInfo Pick(float xPx, float yPx, float paddingPx)
        {
            return _renderer != null ? _renderer.Pick(xPx, yPx, paddingPx) : null;
        }

        public System.Collections.Generic.List<TerrainPickInfo> PickAll(float xPx, float yPx, float radiusPx)
        {
            return _renderer != null ? _renderer.PickAll(xPx, yPx, radiusPx) : new System.Collections.Generic.List<TerrainPickInfo>();
        }

        public void RenderFrame(TerrainCameraState camera, float exaggeration)
        {
            if (_renderer == null) return;
            bool measure = _renderer.Throttled;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            using (var backBuffer = _swapChain.GetBackBuffer<Texture2D>(0))
            using (var rtv = new RenderTargetView(_device, backBuffer))
            {
                _context.ClearRenderTargetView(rtv, TerrainRenderer.SkyColor);
                _renderer.Render(rtv, _pixelWidth, _pixelHeight, camera, exaggeration);
            }
            if (measure) MeasureFrame(t0);
            _swapChain.Present(1, PresentFlags.None);
        }

        private Query _doneQuery;

        /// <summary>
        /// Idle-throttled frames only (the GPU is idle between them, so nothing else is queued): time the
        /// CPU part (everything up to here), then flush and wait for an event query to see when the GPU
        /// has finished this frame's commands. Timestamp queries would be finer but need feature level
        /// 10; the event query works on 9_3. The waiting happens at most 5 times a second.
        /// The governor gets cpu + gpu (no overlap assumed: conservative, so idle never adds detail that
        /// full-rate drawing could not afford).
        /// </summary>
        private void MeasureFrame(long t0)
        {
            try
            {
                if (_doneQuery == null) _doneQuery = new Query(_device, new QueryDescription { Type = QueryType.Event });
                double tick = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                _context.End(_doneQuery);
                _context.Flush();
                long limit = t1 + (long)(250 / tick);
                while (!_context.IsDataAvailable(_doneQuery))
                {
                    if (System.Diagnostics.Stopwatch.GetTimestamp() > limit) return;    // give up: keep the old value
                }
                long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
                _renderer.ReportMeasuredFrame((t1 - t0) * tick, (t2 - t1) * tick);
            }
            catch (Exception ex)
            {
                Terrain3DLog.Write("MeasureFrame EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                _renderer.ReportMeasuredFrame(-1, -1);
            }
        }

        public void Dispose()
        {
            _doneQuery?.Dispose();
            _renderer?.Dispose();
            _swapChain?.Dispose();
            _context?.Dispose();
            _device?.Dispose();
        }
    }
}
