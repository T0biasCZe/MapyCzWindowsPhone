using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using MapRender.Perf;
using MapRender.Raster;
using MapRender.Render;
using SharpDX;
using SharpDX.Direct2D1;
using SharpDX.Direct3D11;
using SharpDX.Mathematics.Interop;

namespace MapRender.D3D.Tiles
{
    /// <summary>
    /// The real GPU-backed ITileDrawSink - PHONE-GPU-RENDERER-PLAN.md Stage 2. FillPath and
    /// StrokePolyline draw natively on the GPU via ID2D1DeviceContext.FillGeometry/DrawGeometry
    /// (see the primitive-mapping table in the plan doc). The Buffer escape hatch (pattern
    /// fill, raster background, marker sprites - still CPU-only, see ITileDrawSink's own doc
    /// comment) keeps working by mutating the same CPU PixelBuffer TileRenderer.RenderCore
    /// already allocates and clears - constructed once per tile and handed in here.
    ///
    /// One tile's GPU and CPU writes can interleave in EITHER order (a pattern-fill entry can
    /// sit between two line-stroke entries in real paint order), so correctness needs the two
    /// sides kept in sync across every switch, not just composited once at the end. This class
    /// does that with a simple two-state ping-pong: whichever side was written to more
    /// recently is "authoritative"; before the other side is touched, the authoritative side's
    /// content is flushed into it first (GPU-drawn content read back into the CPU buffer via a
    /// staging-texture copy; CPU-drawn content re-uploaded into the GPU target as one full-
    /// canvas opaque DrawBitmap - safe as a straight replace because RenderCore's initial
    /// Clear() leaves the WHOLE buffer opaque, so an uploaded frame always fully covers
    /// whatever stale content sat in the reused GPU target from the previous tile). This costs
    /// an extra readback/upload pair only on backend switches within one tile, which real style
    /// data makes rare (see the class's own per-tile perf expectations in the plan doc).
    ///
    /// Not thread-safe, and deliberately holds D2DDeviceHost.Gate for its entire lifetime
    /// (acquired in the constructor, released in Finish) - see Gate's own doc comment for why.
    /// Every public method releases the gate on the way out of an exception too, so a fault
    /// mid-tile (a real risk with COM/GPU code on old hardware) can't leave a future tile
    /// deadlocked waiting for a gate nothing will ever release.
    /// </summary>
    internal sealed class D2DTileSink : ITileDrawSink
    {
        private readonly D2DDeviceHost _host;
        private readonly PixelBuffer _cpu;
        private bool _cpuDirty = true; // buffer already holds Clear()+possibly DrawRasterLayer content before this sink's first draw call
        private bool _gpuSessionOpen;
        private bool _gateHeld;

        // Per-tile metrics - see GpuTileMetrics's own doc comment. Populated as this sink's
        // methods run and frozen (via Finish) into a public snapshot the caller can read back -
        // added alongside the PerfCounters.Time wraps below specifically to answer "what is
        // Tile/Render's time NOT accounted for by Store/Parse/Fill/Stroke/.../Crop actually
        // going to" (readback/upload/gate-wait were previously invisible in the aggregated
        // perf log).
        private long _gateWaitTicks;
        private long _uploadTicks;
        private int _uploadCount;
        private long _readbackTicks;
        private int _readbackCount;
        private long _copyTicks;        // the part of upload/readback spent moving pixels between int[] and the GPU's memory (the rest is GPU waiting)
        private int _fillCallCount;
        private int _strokeCallCount;
        public GpuTileMetrics Metrics;

        public D2DTileSink(D2DDeviceHost host, PixelBuffer buffer)
        {
            _host = host;
            _cpu = buffer;
            long waitStart = Stopwatch.GetTimestamp();
            Monitor.Enter(_host.Gate);
            _gateWaitTicks = Stopwatch.GetTimestamp() - waitStart;
            PerfCounters.Record("Gpu/GateWait", _gateWaitTicks, onUiThread: false);
            _gateHeld = true;
        }

        public PixelBuffer Buffer
        {
            get
            {
                try
                {
                    EnsureCpuAuthoritative();
                    _cpuDirty = true; // caller (pattern/raster/marker code) is about to write into it
                    return _cpu;
                }
                catch { ReleaseGate(); throw; }
            }
        }

        public void FillPath(PathBuilder path, FillRule rule, uint color, float opacity)
        {
            try
            {
                if (path.Contours.Count == 0) return;
                EnsureGpuSessionReady();
                using (var geom = D2DGeometryFactory.BuildFillGeometry(_host.Factory, path, rule))
                using (PerfCounters.Time("Gpu/FillCall", onUiThread: false))
                {
                    var brush = _host.ResourceCache.GetBrush(color, opacity);
                    _host.Context.FillGeometry(geom, brush);
                }
                _fillCallCount++;
            }
            catch { ReleaseGate(); throw; }
        }

        public void StrokePolyline(List<Vec2> points, float strokeWidth, bool roundCap, bool roundJoin, float offset, uint color, float opacity, float[] dashArray)
        {
            try
            {
                if (points.Count < 2 || strokeWidth <= 0f) return;
                // Cheap O(n) prep, not the expensive part - see Stroker.ApplyOffset's doc
                // comment on why this is shared rather than reimplemented here. Applied to the
                // WHOLE polyline once, before Direct2D dashes it natively - a documented, low-
                // risk difference from the CPU sink (which offsets each already-cut dash
                // segment - see PixelBufferSink), since dash-cut positions along an offset
                // curve can differ very slightly from offsetting each already-cut piece
                // independently. No real style data was found to exercise both a nonzero
                // OffsetExpr AND a DashArray on the same symbolizer at once, so this is
                // expected to be moot in practice - flagged rather than silently assumed.
                var pts = offset == 0f ? points : Stroker.ApplyOffset(points, offset);
                EnsureGpuSessionReady();
                // ONE geometry, ONE DrawGeometry call regardless of dash count - Direct2D
                // dashes on-device via the StrokeStyle's own dash array (see
                // D2DResourceCache.GetStrokeStyle and ITileDrawSink's doc comment). Previously
                // (this stage's first pass) TileRenderer pre-cut the line into per-dash
                // sub-polylines and this method built/drew one geometry per segment - hundreds
                // of small COM calls per dashed road, a real measured cost.
                using (var geom = D2DGeometryFactory.BuildStrokeGeometry(_host.Factory, pts))
                using (PerfCounters.Time("Gpu/StrokeCall", onUiThread: false))
                {
                    var brush = _host.ResourceCache.GetBrush(color, opacity);
                    var strokeStyle = _host.ResourceCache.GetStrokeStyle(roundCap, roundJoin, strokeWidth, dashArray);
                    // Native GPU stroking - the whole point of Stage 2, see the plan's
                    // primitive-mapping table. Replaces Stroker.Stroke + ScanlineRasterizer.Fill
                    // (measured ~32s of ~54s of the CPU baseline's Tile/Render total).
                    _host.Context.DrawGeometry(geom, brush, strokeWidth, strokeStyle);
                }
                _strokeCallCount++;
            }
            catch { ReleaseGate(); throw; }
        }

        private const int MaxLinesPerGeometry = 400;     // keeps one geometry (and the time the GPU lock is held for it) bounded

        /// <summary>Opaque lines (the usual case) are merged into one geometry and one DrawGeometry per chunk. A line that is not fully opaque is drawn
        /// one by one: where two translucent lines cross, separate draws blend twice, a merged geometry once - the batch must not change the picture.</summary>
        public void StrokePolylines(List<List<Vec2>> lines, List<float> offsets, float strokeWidth, bool roundCap, bool roundJoin, uint color, float opacity, float[] dashArray)
        {
            bool opaque = (color >> 24) == 255 && opacity >= 1f;
            if (!opaque || lines.Count < 2)
            {
                for (int i = 0; i < lines.Count; i++) StrokePolyline(lines[i], strokeWidth, roundCap, roundJoin, offsets[i], color, opacity, dashArray);
                return;
            }
            try
            {
                if (strokeWidth <= 0f) return;
                var prepared = new List<List<Vec2>>(lines.Count);
                for (int i = 0; i < lines.Count; i++)
                {
                    var pts = lines[i];
                    if (pts.Count < 2) continue;
                    prepared.Add(offsets[i] == 0f ? pts : Stroker.ApplyOffset(pts, offsets[i]));
                }
                if (prepared.Count == 0) return;
                EnsureGpuSessionReady();
                var brush = _host.ResourceCache.GetBrush(color, opacity);
                var strokeStyle = _host.ResourceCache.GetStrokeStyle(roundCap, roundJoin, strokeWidth, dashArray);
                for (int from = 0; from < prepared.Count; from += MaxLinesPerGeometry)
                {
                    int to = Math.Min(prepared.Count, from + MaxLinesPerGeometry);
                    using (var geom = D2DGeometryFactory.BuildStrokeGeometry(_host.Factory, prepared, from, to))
                    using (PerfCounters.Time("Gpu/StrokeCall", onUiThread: false))
                        _host.Context.DrawGeometry(geom, brush, strokeWidth, strokeStyle);
                    _strokeCallCount++;
                }
            }
            catch { ReleaseGate(); throw; }
        }

        public int[] Finish(int outputSize)
        {
            try
            {
                int[] result = null;
                if (_gpuSessionOpen)
                {
                    // The GPU holds the newest pixels and nothing is drawn after this: read just the centre (outputSize^2 of the margin-padded
                    // buffer) straight into the result, instead of all of it into the CPU buffer and then cropping a second copy out of that.
                    _host.Context.EndDraw();
                    _gpuSessionOpen = false;
                    result = new int[outputSize * outputSize];
                    ReadbackRegion(result, outputSize, _cpu.OriginX, _cpu.OriginY, outputSize, outputSize);
                }
                double freq = Stopwatch.Frequency;
                Metrics = new GpuTileMetrics
                {
                    GateWaitMs = _gateWaitTicks * 1000.0 / freq,
                    UploadMs = _uploadTicks * 1000.0 / freq,
                    UploadCount = _uploadCount,
                    ReadbackMs = _readbackTicks * 1000.0 / freq,
                    ReadbackCount = _readbackCount,
                    CopyMs = _copyTicks * 1000.0 / freq,
                    FillCallCount = _fillCallCount,
                    StrokeCallCount = _strokeCallCount,
                };
                return result ?? _cpu.CropCenter(outputSize, outputSize);
            }
            finally { ReleaseGate(); }
        }

        // ---- ping-pong sync -----------------------------------------------------------

        private void EnsureGpuSessionReady()
        {
            if (_cpuDirty)
            {
                CloseGpuSessionIfOpen(); // in case a prior GPU call already opened a session this tile
                UploadCpuBufferToGpuTarget();
                _cpuDirty = false;
            }
            if (!_gpuSessionOpen)
            {
                _host.Context.BeginDraw();
                _gpuSessionOpen = true;
            }
        }

        private void EnsureCpuAuthoritative()
        {
            CloseGpuSessionIfOpen();
        }

        private void CloseGpuSessionIfOpen()
        {
            if (!_gpuSessionOpen) return;
            _host.Context.EndDraw();
            _gpuSessionOpen = false;
            ReadbackGpuTargetIntoCpuBuffer();
        }

        /// <summary>Uploads the CPU buffer's current content as one full-canvas bitmap draw -
        /// see class doc comment for why a straight opaque DrawBitmap is a correct full
        /// replace, not just a blend, given RenderCore's initial Clear().</summary>
        private void UploadCpuBufferToGpuTarget()
        {
            long start = Stopwatch.GetTimestamp();
            int[] src = _cpu.Pixels;
            using (var stream = new DataStream(src.Length * 4, true, true))
            {
                long copyStart = Stopwatch.GetTimestamp();
                Marshal.Copy(src, 0, stream.DataPointer, src.Length);     // same bytes as B,G,R,A per pixel on a little-endian CPU - no per-pixel conversion
                _copyTicks += Stopwatch.GetTimestamp() - copyStart;
                stream.Position = 0;
                var props = new BitmapProperties(new PixelFormat(SharpDX.DXGI.Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied));
                using (var srcBitmap = new Bitmap(_host.Context, new Size2(_cpu.Width, _cpu.Height), stream, _cpu.Width * 4, props))
                {
                    _host.Context.BeginDraw();
                    // No explicit Transform reset here - nothing in this class ever sets
                    // Context.Transform to anything but its default identity, so it's always
                    // already identity by the time this runs.
                    _host.Context.DrawBitmap(srcBitmap, new RawRectangleF(0, 0, _cpu.Width, _cpu.Height), 1f, BitmapInterpolationMode.NearestNeighbor);
                    _host.Context.EndDraw();
                }
            }
            long elapsed = Stopwatch.GetTimestamp() - start;
            _uploadTicks += elapsed;
            _uploadCount++;
            PerfCounters.Record("Gpu/Upload", elapsed, onUiThread: false);
        }

        private void ReadbackGpuTargetIntoCpuBuffer()
        {
            ReadbackRegion(_cpu.Pixels, _cpu.Width, 0, 0, _cpu.Width, _cpu.Height);
        }

        /// <summary>Copies a w x h rectangle (top-left srcX, srcY) of the GPU target into <paramref name="dest"/> (rows dest-stride apart). The target is
        /// B8G8R8A8 premultiplied, and a little-endian int of those bytes is exactly the 0xAARRGGBB the CPU buffer uses, so each row is one block copy.</summary>
        private void ReadbackRegion(int[] dest, int destStride, int srcX, int srcY, int w, int h)
        {
            long start = Stopwatch.GetTimestamp();
            _host.Device.ImmediateContext.CopyResource(_host.RenderTargetTexture, _host.StagingTexture);
            var box = _host.Device.ImmediateContext.MapSubresource(_host.StagingTexture, 0, MapMode.Read, MapFlags.None);
            try
            {
                long copyStart = Stopwatch.GetTimestamp();
                IntPtr rowPtr = IntPtr.Add(box.DataPointer, srcY * box.RowPitch + srcX * 4);
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(rowPtr, dest, y * destStride, w);
                    rowPtr = IntPtr.Add(rowPtr, box.RowPitch);
                }
                _copyTicks += Stopwatch.GetTimestamp() - copyStart;
            }
            finally
            {
                _host.Device.ImmediateContext.UnmapSubresource(_host.StagingTexture, 0);
            }
            long elapsed = Stopwatch.GetTimestamp() - start;
            _readbackTicks += elapsed;
            _readbackCount++;
            PerfCounters.Record("Gpu/Readback", elapsed, onUiThread: false);
        }

        private void ReleaseGate()
        {
            if (!_gateHeld) return;
            _gateHeld = false;
            Monitor.Exit(_host.Gate);
        }
    }

    /// <summary>One tile's GPU-sink cost breakdown, frozen at Finish() - see D2DTileSink.Metrics.
    /// Exists because the aggregated PerfCounters windows (Gpu/GateWait, Gpu/Upload,
    /// Gpu/Readback, Gpu/FillCall, Gpu/StrokeCall) answer "how much of this GPU's time went
    /// where, summed over N tiles" but not "was tile #37 unusually slow, and why" - the caller
    /// (RendererModule) can read this per tile and log it directly.</summary>
    internal struct GpuTileMetrics
    {
        public double GateWaitMs;
        public double UploadMs;
        public int UploadCount;
        public double ReadbackMs;
        public int ReadbackCount;
        public double CopyMs;
        public int FillCallCount;
        public int StrokeCallCount;

        public override string ToString() =>
            "gateWait=" + GateWaitMs.ToString("F1") + "ms" +
            " upload=" + UploadMs.ToString("F1") + "ms(x" + UploadCount + ")" +
            " readback=" + ReadbackMs.ToString("F1") + "ms(x" + ReadbackCount + ")" +
            " pixelCopy=" + CopyMs.ToString("F1") + "ms" +
            " fillCalls=" + FillCallCount + " strokeCalls=" + StrokeCallCount;
    }
}
