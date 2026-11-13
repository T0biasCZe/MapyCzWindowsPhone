using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Br4Decoder;
using MapRender.Platform;
using MapRender.Raster;
using MapRender.Render;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.Mathematics.Interop;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;

namespace MapyCzWpClientRT
{
    /// <summary>
    /// PHONE-GPU-RENDERER-PLAN.md Stage 0's D2D-specific spike - the half S6/S7 did NOT cover.
    /// S6/S7 (DirectXSpike.cs) proved a D3D11 device + SwapChainPanel compositing work on real
    /// hardware, via raw D3D11 + a compiled HLSL pixel shader (hillshade) and raw vertex/index
    /// buffers (the cube). Neither creates an ID2D1Device/DeviceContext, neither does offscreen
    /// render-to-texture + CPU readback, and neither draws anything resembling real tile
    /// geometry (paths, fills, strokes) - all of that is genuinely new ground, exercised here
    /// for the first time.
    ///
    /// Draws ONE REAL bundled .br4 data tile's polygon and line geometry via Direct2D
    /// (FillGeometry/DrawGeometry, real coordinate density from an actual tile, not synthetic
    /// content - see PHONE-SPIKE-RESULTS.md's S6/S7 writeup for why a synthetic tile wasted a
    /// prior round trip), reads the result back to a plain byte[] via a staging texture, and
    /// reports GPU-draw and readback timings. Deliberately does NOT resolve real symbolizer
    /// colours from the style (fixed placeholder colours instead) and skips
    /// circle/sprite/pattern/building geometry - this is a primitives-and-plumbing proof, not
    /// the real ITileDrawSink (that's Stage 1/2's job, and duplicating DrawFeatures' branching
    /// here would risk exactly the kind of two-parallel-implementations bug the label pipeline
    /// already hit once - see LabelModule's class doc comment).
    ///
    /// Same JIT-isolation discipline as DirectXSpikeLauncher (see its own doc comment): the
    /// public entry point takes/returns only plain types (ITileStore, primitives,
    /// D2DTileSpikeResult - none of which mention a SharpDX type), and is NoInlining, so a
    /// SharpDX load failure surfaces as a catchable exception inside the caller's try/catch
    /// rather than crashing the process before that catch is even entered.
    /// </summary>
    internal static class D2DTileSpikeLauncher
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static D2DTileSpikeResult Run(ITileStore tileStore, int dataZ, int dataX, int dataY, int outputSize, Action<string> log)
        {
            return D2DTileSpikeWorker.DrawRealTileAndReadback(tileStore, dataZ, dataX, dataY, outputSize, log);
        }
    }

    /// <summary>Plain-data result - safe to reference directly from SpikePageRT's own fields/
    /// signatures without pulling any SharpDX type into JIT there (see D2DTileSpikeLauncher's
    /// doc comment).</summary>
    internal struct D2DTileSpikeResult
    {
        public bool Success;
        public string Error;

        /// <summary>BGRA byte order, straight rows (no padding) - matches
        /// WriteableBitmap.PixelBuffer's expected layout directly (same convention
        /// RendererModule.DisplayTile and SpikePageRT.BuildBgraBitmap already rely on), so the
        /// caller can hand this straight to a WriteableBitmap with no channel reordering.</summary>
        public byte[] Bgra;
        public int Width, Height;

        /// <summary>Wall-clock ms for the Device.Create + BeginDraw..EndDraw span - NOT proof
        /// the GPU has actually finished rendering by the time this returns (D3D/D2D queue
        /// work; EndDraw's own device-removed check is the only synchronous point here), but a
        /// real, honest submission-cost signal - see the worker's own comment at the timing
        /// site.</summary>
        public double GpuDrawMs;

        /// <summary>CopyResource (render target -> staging) + Map + row copy + Unmap - this
        /// span DOES force a GPU/CPU sync (Map blocks until the copy is visible), so unlike
        /// GpuDrawMs this number reflects real completed work, including whatever of the draw
        /// itself hadn't finished yet when EndDraw returned.</summary>
        public double ReadbackMs;

        public string FeatureLevel;
        public int PolygonCount, LineCount;
    }

    internal static class D2DTileSpikeWorker
    {
        // Placeholder colours (straight alpha, D2D convention) - deliberately fixed rather than
        // resolved from the real style, see the class doc comment. Chosen for contrast against
        // a light background so real tile geometry is easy to judge by eye against the CPU
        // reference render shown alongside it.
        private static readonly RawColor4 BackgroundColor = new RawColor4(0.92f, 0.92f, 0.90f, 1f);
        private static readonly RawColor4 PolygonFillColor = new RawColor4(0.20f, 0.55f, 0.35f, 0.55f);
        private static readonly RawColor4 LineStrokeColor = new RawColor4(0.75f, 0.15f, 0.15f, 1f);
        private const float LineStrokeWidthPx = 2.5f;

        public static D2DTileSpikeResult DrawRealTileAndReadback(ITileStore tileStore, int dataZ, int dataX, int dataY, int outputSize, Action<string> log)
        {
            log = log ?? (_ => { });

            // ---- 1. Real data: fetch + parse the actual bundled .br4 tile -----------------
            byte[] bytes = tileStore.GetBr4Bytes(dataZ, dataX, dataY);
            if (bytes == null)
                return new D2DTileSpikeResult { Success = false, Error = "no bundled data tile at " + dataZ + "-" + dataX + "-" + dataY };

            List<BarrelBlock> blocks;
            try { blocks = Br4Tile.Load(bytes, dataZ); }
            catch (Exception ex) { return new D2DTileSpikeResult { Success = false, Error = "Br4Tile.Load failed: " + ex.Message }; }

            // Identity transform: display tile == data tile, so real local-metres geometry maps
            // straight into 0..outputSize with no dataGrid scaling - keeps this spike decoupled
            // from ComputeCoverSet/style-mapping correctness entirely (see class doc comment).
            var xform = new TileTransform(dataZ, dataX, dataY, dataZ, dataX, dataY, outputSize, 0f);

            var polygonContours = new List<List<Vec2>>();
            var polygonFigureCounts = new List<int>(); // rings per polygon feature, so FillGeometry can group them (even-odd needs all rings of ONE feature in ONE geometry)
            var lines = new List<List<Vec2>>();

            foreach (var block in blocks)
            {
                foreach (var f in block.Features)
                {
                    if (f.Geometry is PolygonGeometry pg)
                    {
                        polygonFigureCounts.Add(pg.Rings.Count);
                        foreach (var ring in pg.Rings)
                        {
                            var contour = new List<Vec2>(ring.Count);
                            foreach (var p in ring) contour.Add(xform.Apply(p));
                            polygonContours.Add(contour);
                        }
                    }
                    else if (f.Geometry is MultiLineGeometry ml)
                    {
                        foreach (var line in ml.Lines)
                        {
                            if (line.Count < 2) continue;
                            var pts = new List<Vec2>(line.Count);
                            foreach (var p in line) pts.Add(xform.Apply(p));
                            lines.Add(pts);
                        }
                    }
                    // Point/Circle/other geometry kinds: out of scope for this spike - see class
                    // doc comment.
                }
            }
            log("D2D spike: parsed real tile " + dataZ + "-" + dataX + "-" + dataY + " -> " +
                polygonFigureCounts.Count + " polygon features (" + polygonContours.Count + " rings), " +
                lines.Count + " line features");

            // ---- 2. Device + offscreen D2D render target -----------------------------------
            var sw = Stopwatch.StartNew();
            Device device = null;
            Texture2D renderTargetTexture = null;
            Texture2D stagingTexture = null;
            SharpDX.Direct2D1.Factory1 d2dFactory = null;
            SharpDX.Direct2D1.Device d2dDevice = null;
            SharpDX.Direct2D1.DeviceContext d2dContext = null;
            SharpDX.Direct2D1.Bitmap1 targetBitmap = null;
            string featureLevel = "?";

            try
            {
                // Same request as DirectXSpike's AttachDeviceAndPanel (9_3 first, matching real
                // WP8.1 hardware) - but a SEPARATE device instance, not shared with any S6/S7
                // run, so this genuinely re-exercises BgraSupport device creation on its own
                // rather than piggybacking on an already-proven one.
                var featureLevels = new[] { FeatureLevel.Level_9_3, FeatureLevel.Level_9_1 };
                device = new Device(DriverType.Hardware, DeviceCreationFlags.BgraSupport, featureLevels);
                featureLevel = device.FeatureLevel.ToString();
                log("D2D spike: D3D11 device created, feature level=" + featureLevel);

                var texDesc = new Texture2DDescription
                {
                    Width = outputSize,
                    Height = outputSize,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = SharpDX.DXGI.Format.B8G8R8A8_UNorm,
                    SampleDescription = new SharpDX.DXGI.SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget,
                    CpuAccessFlags = CpuAccessFlags.None,
                    OptionFlags = ResourceOptionFlags.None,
                };
                renderTargetTexture = new Texture2D(device, texDesc);

                using (var dxgiDevice = device.QueryInterface<SharpDX.DXGI.Device>())
                {
                    d2dFactory = new SharpDX.Direct2D1.Factory1(SharpDX.Direct2D1.FactoryType.SingleThreaded);
                    d2dDevice = new SharpDX.Direct2D1.Device(d2dFactory, dxgiDevice);
                }
                d2dContext = new SharpDX.Direct2D1.DeviceContext(d2dDevice, SharpDX.Direct2D1.DeviceContextOptions.None);
                log("D2D spike: ID2D1Device + DeviceContext created from the D3D11 device's DXGI surface");

                using (var surface = renderTargetTexture.QueryInterface<SharpDX.DXGI.Surface>())
                {
                    var bp = new SharpDX.Direct2D1.BitmapProperties1(
                        new SharpDX.Direct2D1.PixelFormat(SharpDX.DXGI.Format.B8G8R8A8_UNorm, SharpDX.Direct2D1.AlphaMode.Premultiplied),
                        96, 96,
                        SharpDX.Direct2D1.BitmapOptions.Target | SharpDX.Direct2D1.BitmapOptions.CannotDraw);
                    targetBitmap = new SharpDX.Direct2D1.Bitmap1(d2dContext, surface, bp);
                }
                d2dContext.Target = targetBitmap;
                log("D2D spike: offscreen render target bound (" + outputSize + "x" + outputSize + ")");

                // ---- 3. Draw the real geometry ----------------------------------------------
                d2dContext.BeginDraw();
                d2dContext.Clear(BackgroundColor);

                using (var fillBrush = new SharpDX.Direct2D1.SolidColorBrush(d2dContext, PolygonFillColor))
                {
                    int ringCursor = 0;
                    foreach (int ringCount in polygonFigureCounts)
                    {
                        // All rings of ONE polygon feature go into ONE PathGeometry with
                        // FillMode.Alternate (even-odd) - matches TileRenderer.DrawPolygon's
                        // FillRule.EvenOdd exactly, same reason (ring winding convention was
                        // never confirmed - BR4-FORMAT-SPEC.md 6.9/10 - even-odd is correct
                        // regardless of which winding the real encoder used).
                        using (var geom = new SharpDX.Direct2D1.PathGeometry(d2dFactory))
                        {
                            using (var sink = geom.Open())
                            {
                                for (int i = 0; i < ringCount; i++)
                                    AddClosedFigure(sink, polygonContours[ringCursor + i]);
                                sink.SetFillMode(SharpDX.Direct2D1.FillMode.Alternate);
                                sink.Close();
                            }
                            d2dContext.FillGeometry(geom, fillBrush);
                        }
                        ringCursor += ringCount;
                    }
                }

                using (var strokeBrush = new SharpDX.Direct2D1.SolidColorBrush(d2dContext, LineStrokeColor))
                using (var strokeStyle = new SharpDX.Direct2D1.StrokeStyle(d2dFactory, new SharpDX.Direct2D1.StrokeStyleProperties
                {
                    StartCap = SharpDX.Direct2D1.CapStyle.Round,
                    EndCap = SharpDX.Direct2D1.CapStyle.Round,
                    LineJoin = SharpDX.Direct2D1.LineJoin.Round,
                    DashStyle = SharpDX.Direct2D1.DashStyle.Solid,
                }))
                {
                    foreach (var pts in lines)
                    {
                        using (var geom = new SharpDX.Direct2D1.PathGeometry(d2dFactory))
                        {
                            using (var sink = geom.Open())
                            {
                                AddOpenFigure(sink, pts);
                                sink.Close();
                            }
                            // Native GPU stroking - this call is the whole point of the
                            // conversion (see PHONE-GPU-RENDERER-PLAN.md's primitive-mapping
                            // table): it replaces Stroker.Stroke + ScanlineRasterizer.Fill,
                            // measured as ~32s of the ~54s CPU baseline's Tile/Render total.
                            d2dContext.DrawGeometry(geom, strokeBrush, LineStrokeWidthPx, strokeStyle);
                        }
                    }
                }

                d2dContext.EndDraw();
                sw.Stop();
                double gpuDrawMs = sw.Elapsed.TotalMilliseconds;
                log("D2D spike: BeginDraw..EndDraw (submission) took " + gpuDrawMs.ToString("F1") + "ms - " +
                    "NOT proof the GPU finished by now, see ReadbackMs for a synced number");

                // ---- 4. Read back to a plain byte[] --------------------------------------------
                var swReadback = Stopwatch.StartNew();
                var stagingDesc = texDesc;
                stagingDesc.Usage = ResourceUsage.Staging;
                stagingDesc.BindFlags = BindFlags.None;
                stagingDesc.CpuAccessFlags = CpuAccessFlags.Read;
                stagingTexture = new Texture2D(device, stagingDesc);
                device.ImmediateContext.CopyResource(renderTargetTexture, stagingTexture);

                var box = device.ImmediateContext.MapSubresource(stagingTexture, 0, SharpDX.Direct3D11.MapMode.Read, MapFlags.None);
                byte[] bgra;
                try
                {
                    bgra = new byte[outputSize * outputSize * 4];
                    IntPtr rowPtr = box.DataPointer;
                    int rowBytes = outputSize * 4;
                    for (int row = 0; row < outputSize; row++)
                    {
                        Marshal.Copy(rowPtr, bgra, row * rowBytes, rowBytes);
                        rowPtr = IntPtr.Add(rowPtr, box.RowPitch);
                    }
                }
                finally
                {
                    device.ImmediateContext.UnmapSubresource(stagingTexture, 0);
                }
                swReadback.Stop();
                double readbackMs = swReadback.Elapsed.TotalMilliseconds;
                log("D2D spike: readback (CopyResource+Map+copy) took " + readbackMs.ToString("F1") + "ms - this span DOES sync with the GPU");

                return new D2DTileSpikeResult
                {
                    Success = true,
                    Bgra = bgra,
                    Width = outputSize,
                    Height = outputSize,
                    GpuDrawMs = gpuDrawMs,
                    ReadbackMs = readbackMs,
                    FeatureLevel = featureLevel,
                    PolygonCount = polygonFigureCounts.Count,
                    LineCount = lines.Count,
                };
            }
            catch (Exception ex)
            {
                return new D2DTileSpikeResult { Success = false, Error = ex.GetType().Name + " hr=0x" + ex.HResult.ToString("X8") + " " + ex.Message, FeatureLevel = featureLevel };
            }
            finally
            {
                // Dispose order: bitmap/context/device before the factory that created them,
                // textures/device last - COM ref-counting doesn't strictly require this order,
                // but it matches DirectXSpike's own teardown discipline rather than leaving it
                // to finalizers on a platform where GPU resource leaks are hard to diagnose.
                if (targetBitmap != null) targetBitmap.Dispose();
                if (d2dContext != null) d2dContext.Dispose();
                if (d2dDevice != null) d2dDevice.Dispose();
                if (d2dFactory != null) d2dFactory.Dispose();
                if (stagingTexture != null) stagingTexture.Dispose();
                if (renderTargetTexture != null) renderTargetTexture.Dispose();
                if (device != null) device.Dispose();
            }
        }

        private static void AddClosedFigure(SharpDX.Direct2D1.GeometrySink sink, List<Vec2> ring)
        {
            if (ring.Count < 3) return;
            sink.BeginFigure(new RawVector2(ring[0].X, ring[0].Y), SharpDX.Direct2D1.FigureBegin.Filled);
            for (int i = 1; i < ring.Count; i++)
                sink.AddLine(new RawVector2(ring[i].X, ring[i].Y));
            sink.EndFigure(SharpDX.Direct2D1.FigureEnd.Closed);
        }

        private static void AddOpenFigure(SharpDX.Direct2D1.GeometrySink sink, List<Vec2> pts)
        {
            sink.BeginFigure(new RawVector2(pts[0].X, pts[0].Y), SharpDX.Direct2D1.FigureBegin.Hollow);
            for (int i = 1; i < pts.Count; i++)
                sink.AddLine(new RawVector2(pts[i].X, pts[i].Y));
            sink.EndFigure(SharpDX.Direct2D1.FigureEnd.Open);
        }
    }
}
