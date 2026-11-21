using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using MapRender.D3D.Tiles;
using MapRender.Label;
using MapRender.Raster;
using MapRender.Render;
using MapRender.Style;
using MapyCzWpClientRT.Modules.Renderer;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>A map tile as a texture with its full mip chain, as raw BGRA ints (0xAARRGGBB, which is B8G8R8A8_UNorm byte order on a little-endian
    /// CPU). No GPU object in here, so it can be built on a background thread.</summary>
    internal sealed class TerrainTexture
    {
        public int Width, Height;
        public int[][] Levels;      // [0] = full size, each next level half the size, down to 1x1
    }

    /// <summary>
    /// Produces the pixels of one map tile for the 3D map's textures: the app's own tile renderer (the same pixels the old 2D map showed, from the same
    /// disk cache), so the terrain needs no map styling of its own - roads, forests, water, dashes and patterns all arrive pre-drawn. Tiles are drawn
    /// into textures rather than as 3D lines: a vector line drawn in 3D either floats above the ground between mesh vertices or cuts through it; real
    /// engines rasterise vectors into a texture and project that.
    ///
    /// CPU + GPU-for-tiles only, never the renderer's own device: it runs entirely off the UI thread (tile rendering uses its own Direct2D device,
    /// serialized by D2DDeviceHost.Gate) and hands finished CPU arrays back to the caller.
    /// </summary>
    internal static class MapTileRaster
    {
        private static D2DDeviceHost _gpu;
        private static bool _gpuTried;
        private static readonly object _gpuLock = new object();

        // ---- tiles -------------------------------------------------------------------------

        /// <summary>Disk cache first; otherwise render with the GPU sink when available and store the result so later visits benefit. A pixels-only cache
        /// entry is re-rendered, because the labels are wanted too.</summary>
        internal static int[] GetTile(int zoom, MapStyle style, RTTileStore store, MapRender.Platform.IImageDecoder decoder, int x, int y,
            double scale, int ts, out List<LabelCandidate> labels, out bool fromCache)
        {
            int[] cachedPixels = DiskTileCache.TryLoad(zoom, x, y, scale, ts, out labels, store.Style.Suffix);
            if (cachedPixels != null && labels != null)
            {
                fromCache = true;
                return cachedPixels;
            }

            fromCache = false;
            D2DDeviceHost host = GetGpuHost(scale);
            D2DTileSink sink = null;
            Func<PixelBuffer, ITileDrawSink> sinkFactory = null;
            if (host != null) sinkFactory = buf => sink = new D2DTileSink(host, buf);

            // Per-tile timing: how much of the render was waiting on source data (network on a
            // miss, disk on a hit) versus everything else (parse, rasterise, GPU, readback).
            var timing = new TimingTileStore(store);
            var total = Stopwatch.StartNew();
            bool hasData;
            int[] pixels = TileRenderer.Render(style, timing, decoder, zoom, x, y, out hasData, out labels, sinkFactory, (float)scale);
            long renderMs = total.ElapsedMilliseconds;
            if (hasData) SaveLater(zoom, x, y, scale, pixels, labels, store.Style.Suffix);
            Terrain3DLog.Write("map tile z" + zoom + "/" + x + "/" + y + ": render " + renderMs + " ms = source data " + timing.StoreMs +
                               " ms (" + timing.StoreCalls + " fetches, " + timing.StoreKb + " KB) + other " + (renderMs - timing.StoreMs) +
                               " ms; save " + (total.ElapsedMilliseconds - renderMs) + " ms (hand-off)" +
                               (sink != null ? "; gpu " + sink.Metrics : "; CPU rasteriser") +
                               (TileRenderer.LastTimings != null ? "; " + TileRenderer.LastTimings : ""));
            return pixels;
        }

        // ---- deferred cache writes ---------------------------------------------------------

        private sealed class PendingSave
        {
            public int Z, X, Y;
            public double Scale;
            public int[] Pixels;
            public List<LabelCandidate> Labels;
            public string Suffix;
        }

        private const int MaxPendingSaves = 8;      // each holds a tile's pixels (~0.6 MB); beyond this the render thread writes itself (back-pressure)
        private static readonly Queue<PendingSave> _saves = new Queue<PendingSave>();
        private static bool _saveRunning;

        /// <summary>Writing a tile to the disk cache (RLE + file) took ~100 ms on the render thread, delaying the tile and the next render. A single
        /// low-priority thread does it instead. The pixels and labels are only read after the render (the texture build and label conversion read
        /// them too), so sharing the arrays is safe. A full queue falls back to writing in place so memory cannot grow without bound.</summary>
        private static void SaveLater(int zoom, int x, int y, double scale, int[] pixels, List<LabelCandidate> labels, string suffix)
        {
            bool inline = false, start = false;
            lock (_saves)
            {
                if (_saves.Count >= MaxPendingSaves) inline = true;
                else
                {
                    _saves.Enqueue(new PendingSave { Z = zoom, X = x, Y = y, Scale = scale, Pixels = pixels, Labels = labels, Suffix = suffix });
                    if (!_saveRunning) { _saveRunning = true; start = true; }
                }
            }
            if (inline) DiskTileCache.Save(zoom, x, y, scale, pixels, labels, suffix);
            else if (start) LowPriorityWork.Run(SavePump);
        }

        private static void SavePump()
        {
            while (true)
            {
                PendingSave p;
                lock (_saves)
                {
                    if (_saves.Count == 0) { _saveRunning = false; return; }
                    p = _saves.Dequeue();
                }
                DiskTileCache.Save(p.Z, p.X, p.Y, p.Scale, p.Pixels, p.Labels, p.Suffix);   // catches its own failures
            }
        }

        /// <summary>Decorator that times the source-data fetches of one tile render (RTTileStore's
        /// GetBr4Bytes goes disk cache -> network). One instance per tile.</summary>
        private sealed class TimingTileStore : MapRender.Platform.ITileStore
        {
            private readonly MapRender.Platform.ITileStore _inner;
            public long StoreMs, StoreKb;
            public int StoreCalls;

            public TimingTileStore(MapRender.Platform.ITileStore inner) { _inner = inner; }

            public byte[] GetBr4Bytes(int zoom, long x, long y)
            {
                var sw = Stopwatch.StartNew();
                byte[] b = _inner.GetBr4Bytes(zoom, x, y);
                StoreMs += sw.ElapsedMilliseconds; StoreCalls++;
                if (b != null) StoreKb += b.Length / 1024;
                return b;
            }

            public byte[] GetSpriteBytes(string key) { return _inner.GetSpriteBytes(key); }

            public byte[] GetRasterLayerBytes(string path, int zoom, long x, long y)
            {
                var sw = Stopwatch.StartNew();
                byte[] b = _inner.GetRasterLayerBytes(path, zoom, x, y);
                StoreMs += sw.ElapsedMilliseconds; StoreCalls++;
                if (b != null) StoreKb += b.Length / 1024;
                return b;
            }
        }

        /// <summary>Own app-lifetime Direct2D tile device (never disposed), created once, sized for the largest render scale.
        /// NoInlining so a SharpDX load failure is a catchable exception here, not a JIT crash.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static D2DDeviceHost GetGpuHost(double scale)
        {
            lock (_gpuLock)
            {
                if (_gpuTried) return _gpu;
                _gpuTried = true;
                try
                {
                    const double maxScale = 2.0;
                    int bufSize = (int)Math.Round(TileRenderer.OutputSize * maxScale) + (int)(2 * TileRenderer.Margin * maxScale);
                    _gpu = D2DDeviceHost.Create(bufSize);
                    Terrain3DLog.Write("map tiles: GPU host created (" + _gpu.FeatureLevelName + ")");
                }
                catch (Exception ex)
                {
                    Terrain3DLog.Write("map tiles: GPU host FAILED, using the CPU rasteriser: " + ex.GetType().Name);
                    _gpu = null;
                }
                return _gpu;
            }
        }

        // ---- textures ----------------------------------------------------------------------

        private const int MissingTileColor = unchecked((int)0xFFE8E4DC);

        /// <summary>One map tile as a texture with a full mip chain. Opaque by construction: the
        /// map's background is opaque, so forcing alpha to 255 only guards against a stray
        /// non-opaque pixel showing the sky through the ground.</summary>
        internal static TerrainTexture BuildTexture(int[] tile, int size)
        {
            var level0 = new int[size * size];
            if (tile == null || tile.Length < size * size)
            {
                for (int i = 0; i < level0.Length; i++) level0[i] = MissingTileColor;
            }
            else
            {
                for (int i = 0; i < level0.Length; i++) level0[i] = tile[i] | unchecked((int)0xFF000000);
            }

            var levels = new List<int[]> { level0 };
            int w = size, h = size;
            int[] prev = level0;
            while (w > 1 || h > 1)
            {
                int nw = Math.Max(1, w >> 1), nh = Math.Max(1, h >> 1);
                var next = new int[nw * nh];
                for (int y = 0; y < nh; y++)
                {
                    int y0 = Math.Min(2 * y, h - 1), y1 = Math.Min(2 * y + 1, h - 1);
                    for (int x = 0; x < nw; x++)
                    {
                        int x0 = Math.Min(2 * x, w - 1), x1 = Math.Min(2 * x + 1, w - 1);
                        int p0 = prev[y0 * w + x0], p1 = prev[y0 * w + x1], p2 = prev[y1 * w + x0], p3 = prev[y1 * w + x1];
                        int r = (((p0 >> 16) & 255) + ((p1 >> 16) & 255) + ((p2 >> 16) & 255) + ((p3 >> 16) & 255) + 2) >> 2;
                        int g = (((p0 >> 8) & 255) + ((p1 >> 8) & 255) + ((p2 >> 8) & 255) + ((p3 >> 8) & 255) + 2) >> 2;
                        int bl = ((p0 & 255) + (p1 & 255) + (p2 & 255) + (p3 & 255) + 2) >> 2;
                        next[y * nw + x] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | bl;
                    }
                }
                levels.Add(next);
                prev = next; w = nw; h = nh;
            }

            return new TerrainTexture { Width = size, Height = size, Levels = levels.ToArray() };
        }
    }
}
