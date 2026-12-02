using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using MapRender.Native;
using MapRender.Raster;
using MapRender.Render;

// Silverlight version of the GPU tile sink (the WinRT app's MapRender.D3D/Tiles/D2DDeviceHost + D2DTileSink on SharpDX 4.2 Direct2D): same names, same
// ping-pong between the CPU PixelBuffer and the GPU target, but the Direct2D calls go to the native MapRender.Native.TileRasterizer, because SharpDX 2.6.3 (the
// only SharpDX with a Silverlight build) has no Direct2D. FillPath / StrokePolyline(s) pass flat float arrays of points across; Upload / Readback move the
// pixels. A failing Create (no D3D11/D2D) is the caller's cue to use the CPU rasteriser (MapTileRaster.GetGpuHost catches it).
namespace MapRender.D3D.Tiles
{
    /// <summary>The native Direct2D tile device + render target, plus the lock that lets only one tile use it at a time. Created once, for the biggest tile.</summary>
    public sealed class D2DDeviceHost
    {
        internal readonly TileRasterizer Rasterizer;
        internal readonly object Gate = new object();
        public readonly int BufSize;
        public readonly string FeatureLevelName;

        private D2DDeviceHost(TileRasterizer rasterizer, int bufSize)
        {
            Rasterizer = rasterizer;
            BufSize = bufSize;
            FeatureLevelName = rasterizer.FeatureLevel;
        }

        /// <summary>Throws when the native device cannot be created.</summary>
        public static D2DDeviceHost Create(int size)
        {
            return new D2DDeviceHost(new TileRasterizer(size), size);
        }
    }

    internal sealed class D2DTileSink : ITileDrawSink
    {
        private const int MaxLinesPerGeometry = 400;     // keeps one geometry (and the time the tile device is locked for it) bounded

        private readonly D2DDeviceHost _host;
        private readonly PixelBuffer _cpu;
        private bool _cpuDirty = true;      // the buffer already holds Clear() + possibly raster-layer content before this sink's first draw call
        private bool _gpuSessionOpen;
        private bool _gateHeld;
        private int _fills, _strokes, _uploads, _readbacks;
        private long _uploadTicks, _readbackTicks, _gateTicks;

        /// <summary>Per-tile timing for the log line of MapTileRaster.</summary>
        public string Metrics;

        public D2DTileSink(D2DDeviceHost host, PixelBuffer buffer)
        {
            _host = host;
            _cpu = buffer;
            long start = Stopwatch.GetTimestamp();
            Monitor.Enter(_host.Gate);
            _gateTicks = Stopwatch.GetTimestamp() - start;
            _gateHeld = true;
        }

        public PixelBuffer Buffer
        {
            get
            {
                try
                {
                    CloseGpuSessionIfOpen();        // the CPU buffer must be the newest before anyone writes into it
                    _cpuDirty = true;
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
                var points = new List<float>();
                var counts = new List<int>();
                foreach (List<Vec2> contour in path.Contours)
                {
                    if (contour.Count < 3) continue;
                    counts.Add(contour.Count);
                    for (int i = 0; i < contour.Count; i++) { points.Add(contour[i].X); points.Add(contour[i].Y); }
                }
                if (counts.Count == 0) return;
                EnsureGpuSessionReady();
                _host.Rasterizer.FillContours(points.ToArray(), counts.ToArray(), rule == FillRule.EvenOdd, color, opacity);
                _fills++;
            }
            catch { ReleaseGate(); throw; }
        }

        public void StrokePolyline(List<Vec2> points, float strokeWidth, bool roundCap, bool roundJoin, float offset, uint color, float opacity, float[] dashArray)
        {
            try
            {
                if (points.Count < 2 || strokeWidth <= 0f) return;
                List<Vec2> pts = offset == 0f ? points : Stroker.ApplyOffset(points, offset);
                var flat = new float[pts.Count * 2];
                for (int i = 0; i < pts.Count; i++) { flat[2 * i] = pts[i].X; flat[2 * i + 1] = pts[i].Y; }
                EnsureGpuSessionReady();
                _host.Rasterizer.StrokeLines(flat, new[] { pts.Count }, strokeWidth, roundCap, roundJoin, color, opacity, dashArray != null && dashArray.Length > 0 ? dashArray : null);
                _strokes++;
            }
            catch { ReleaseGate(); throw; }
        }

        /// <summary>Opaque lines (the usual case) are merged into one geometry and one draw per chunk. A line that is not fully opaque is drawn one by one: where
        /// two translucent lines cross, separate draws blend twice, a merged geometry once - the batch must not change the picture.</summary>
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
                    List<Vec2> pts = lines[i];
                    if (pts.Count < 2) continue;
                    prepared.Add(offsets[i] == 0f ? pts : Stroker.ApplyOffset(pts, offsets[i]));
                }
                if (prepared.Count == 0) return;
                EnsureGpuSessionReady();
                float[] dash = dashArray != null && dashArray.Length > 0 ? dashArray : null;
                for (int from = 0; from < prepared.Count; from += MaxLinesPerGeometry)
                {
                    int to = Math.Min(prepared.Count, from + MaxLinesPerGeometry);
                    int total = 0;
                    for (int i = from; i < to; i++) total += prepared[i].Count;
                    var flat = new float[total * 2];
                    var counts = new int[to - from];
                    int at = 0;
                    for (int i = from; i < to; i++)
                    {
                        List<Vec2> line = prepared[i];
                        counts[i - from] = line.Count;
                        for (int j = 0; j < line.Count; j++) { flat[at++] = line[j].X; flat[at++] = line[j].Y; }
                    }
                    _host.Rasterizer.StrokeLines(flat, counts, strokeWidth, roundCap, roundJoin, color, opacity, dash);
                    _strokes++;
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
                    // The GPU holds the newest pixels and nothing is drawn after this: read just the centre (outputSize^2 of the margin-padded buffer).
                    _host.Rasterizer.EndDraw();
                    _gpuSessionOpen = false;
                    long start = Stopwatch.GetTimestamp();
                    result = _host.Rasterizer.Readback(_cpu.OriginX, _cpu.OriginY, outputSize, outputSize);
                    _readbackTicks += Stopwatch.GetTimestamp() - start;
                    _readbacks++;
                }
                double ms = 1000.0 / Stopwatch.Frequency;
                Metrics = "gateWait=" + (_gateTicks * ms).ToString("F1") + "ms upload=" + (_uploadTicks * ms).ToString("F1") + "ms(x" + _uploads + ") readback=" +
                          (_readbackTicks * ms).ToString("F1") + "ms(x" + _readbacks + ") fills=" + _fills + " strokes=" + _strokes;
                return result ?? _cpu.CropCenter(outputSize, outputSize);
            }
            finally { ReleaseGate(); }
        }

        // ---- ping-pong sync between the CPU buffer and the GPU target ----

        private void EnsureGpuSessionReady()
        {
            if (_cpuDirty)
            {
                CloseGpuSessionIfOpen();
                long start = Stopwatch.GetTimestamp();
                _host.Rasterizer.Upload(_cpu.Pixels, _cpu.Width, _cpu.Height);      // an opaque full-canvas draw: a straight replace
                _uploadTicks += Stopwatch.GetTimestamp() - start;
                _uploads++;
                _cpuDirty = false;
            }
            if (!_gpuSessionOpen)
            {
                _host.Rasterizer.BeginDraw();
                _gpuSessionOpen = true;
            }
        }

        private void CloseGpuSessionIfOpen()
        {
            if (!_gpuSessionOpen) return;
            _host.Rasterizer.EndDraw();
            _gpuSessionOpen = false;
            long start = Stopwatch.GetTimestamp();
            int[] all = _host.Rasterizer.Readback(0, 0, _cpu.Width, _cpu.Height);
            Array.Copy(all, _cpu.Pixels, Math.Min(all.Length, _cpu.Pixels.Length));
            _readbackTicks += Stopwatch.GetTimestamp() - start;
            _readbacks++;
        }

        private void ReleaseGate()
        {
            if (!_gateHeld) return;
            _gateHeld = false;
            Monitor.Exit(_host.Gate);
        }
    }
}
