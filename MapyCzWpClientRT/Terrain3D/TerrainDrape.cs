using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MapRender.D3D.Tiles;
using MapRender.Label;
using MapRender.Raster;
using MapRender.Render;
using MapRender.Style;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Modules.Renderer;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>A map image for one terrain chunk, with its full mip chain, as raw BGRA ints
    /// (0xAARRGGBB, which is B8G8R8A8_UNorm byte order on a little-endian CPU). No GPU object in
    /// here, so it survives a device re-creation and can be built on a background thread.</summary>
    internal sealed class TerrainTexture
    {
        public int Width, Height;
        public int[][] Levels;      // [0] = full size, each next level half the size, down to 1x1
    }

    /// <summary>A place name to stand on the terrain (a village, hut, pass...). Position in the
    /// scene's local metres; SizePx is the on-screen text height.</summary>
    internal sealed class PlaceLabel
    {
        public string Text;
        public float X, Y, Z;
        public float SizePx;
    }

    /// <summary>
    /// Produces the "draped map": for each terrain chunk, the app's own 2D map tiles (the same
    /// pixels the 2D map shows, from the same disk cache) packed into one texture that the
    /// terrain shader samples instead of its altitude colour ramp. The 3D page therefore needs no
    /// map styling of its own - roads, forests, water, dashes and patterns all arrive pre-drawn.
    /// Also harvests the tiles' point-label candidates (village names etc.) as billboards.
    ///
    /// Why textures and not 3D lines: a vector line drawn in 3D either floats above the ground
    /// between mesh vertices or cuts through it; real engines rasterise vectors into a texture
    /// and project that. This is the same idea with the rasteriser we already have.
    ///
    /// CPU + GPU-for-tiles only, never the page's own device: it runs entirely off the UI thread
    /// (tile rendering uses its own Direct2D device, serialized by D2DDeviceHost.Gate, exactly as
    /// the 2D map does), and hands finished CPU arrays back through callbacks.
    /// </summary>
    internal static class TerrainDrapeLoader
    {
        /// <summary>z14 = 2x2 tiles per z13 terrain chunk. Higher zooms sharpen the near field
        /// but cost 4x the tiles per step; this is the cheap first cut.</summary>
        public const int DrapeZoom = 14;
        public const int MaxPlaceLabels = 40;

        private static D2DDeviceHost _gpu;
        private static bool _gpuTried;
        private static readonly object _gpuLock = new object();

        public static Task RunAsync(TerrainScene scene, Func<bool> cancelled,
            Action<int, TerrainTexture> onTile, Action<List<PlaceLabel>> onLabels, Action<string> status)
        {
            return Task.Run(() =>
            {
                try { Run(scene, cancelled, onTile, onLabels, status); }
                catch (Exception ex)
                {
                    Terrain3DLog.Write("drape EXCEPTION " + ex);
                    status("Map drape failed: " + ex.GetType().Name + ": " + ex.Message);
                }
            });
        }

        private static void Run(TerrainScene scene, Func<bool> cancelled,
            Action<int, TerrainTexture> onTile, Action<List<PlaceLabel>> onLabels, Action<string> status)
        {
            var clock = Stopwatch.StartNew();
            HeightField field = scene.Field;
            var store = new RTTileStore();
            var decoder = new RTImageDecoder();

            MapStyle style;
            using (var ms = new MemoryStream(store.GetStyleBytes()))
                style = StyleReader.Load(ms);

            double scale = TileScaleSettings.Load();
            int ts = (int)Math.Round(TileRenderer.OutputSize * scale);
            int tilesPerSide = 1 << (DrapeZoom - field.Zoom);          // 2
            Terrain3DLog.Write("drape begin: z" + DrapeZoom + ", scale " + scale + ", " + ts + "px tiles, " +
                               (field.TilesX * field.TilesY) + " chunks of " + (tilesPerSide * ts) + "px");

            // One job per map tile, nearest the camera first, so the middle of the view turns into
            // real map after the first couple of tiles instead of after a whole 2x2 chunk. The
            // camera starts on the field's origin, so "nearest" is distance from local (0,0).
            var jobs = new List<TileJob>();
            for (int chunk = 0; chunk < field.TilesX * field.TilesY; chunk++)
            {
                int cx = chunk % field.TilesX, cy = chunk / field.TilesX;
                for (int b = 0; b < tilesPerSide; b++)
                {
                    for (int a = 0; a < tilesPerSide; a++)
                    {
                        var job = new TileJob
                        {
                            Slot = chunk * tilesPerSide * tilesPerSide + b * tilesPerSide + a,
                            TileX = (field.FirstTileX + cx) * tilesPerSide + a,
                            TileY = (field.FirstTileY + cy) * tilesPerSide + b,
                        };
                        double lx, lz;
                        field.TileFractionToLocal((job.TileX + 0.5) / tilesPerSide, (job.TileY + 0.5) / tilesPerSide, out lx, out lz);
                        job.Distance = Math.Sqrt(lx * lx + lz * lz);
                        jobs.Add(job);
                    }
                }
            }
            jobs.Sort((p, q) => p.Distance.CompareTo(q.Distance));

            var allCandidates = new List<Candidate>();
            int fromDisk = 0, rendered = 0, done = 0, next = -1;

            // Two workers pulling from the sorted list (like the 2D map's two render slots), so
            // the queue order is exactly the nearest-first order above.
            var workers = new Task[2];
            for (int w = 0; w < workers.Length; w++)
            {
                workers[w] = Task.Run(() =>
                {
                    while (true)
                    {
                        int index = Interlocked.Increment(ref next);
                        if (index >= jobs.Count || cancelled()) return;
                        TileJob job = jobs[index];
                        try
                        {
                            List<LabelCandidate> labels;
                            bool cached;
                            int[] px = GetTile(style, store, decoder, job.TileX, job.TileY, scale, ts, out labels, out cached);
                            TerrainTexture texture = BuildTexture(px, ts);

                            int n;
                            lock (allCandidates)
                            {
                                if (cached) fromDisk++; else rendered++;
                                n = ++done;
                                if (labels != null)
                                    foreach (var l in labels)
                                        if (l.Kind == LabelGeometryKind.Point)
                                            allCandidates.Add(new Candidate { Label = l, TileX = job.TileX, TileY = job.TileY });
                            }
                            status("Draping map (" + n + "/" + jobs.Count + ")...");
                            Terrain3DLog.Write("drape tile slot " + job.Slot + " ready at " + clock.ElapsedMilliseconds + " ms (" + n + "/" + jobs.Count +
                                               "; " + fromDisk + " from cache, " + rendered + " rendered)");
                            onTile(job.Slot, texture);
                        }
                        catch (Exception ex)
                        {
                            Terrain3DLog.Write("drape tile " + job.TileX + "," + job.TileY + " EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                        }
                    }
                });
            }
            Task.WaitAll(workers);
            if (cancelled()) { Terrain3DLog.Write("drape cancelled"); return; }

            List<PlaceLabel> places = BuildPlaceLabels(field, allCandidates, ts, scale);
            Terrain3DLog.Write("drape: " + allCandidates.Count + " point-label candidates -> " + places.Count + " place labels");
            onLabels(places);

            string summary = "map draped: " + fromDisk + " tiles from cache + " + rendered + " rendered in " + clock.ElapsedMilliseconds + " ms, " + places.Count + " names";
            Terrain3DLog.Write("drape complete: " + summary);
            status(summary);
        }

        private sealed class TileJob
        {
            public int Slot, TileX, TileY;
            public double Distance;
        }

        private struct Candidate
        {
            public LabelCandidate Label;
            public int TileX, TileY;
        }

        // ---- tiles -------------------------------------------------------------------------

        /// <summary>Disk cache first (the 2D map writes the same entries); otherwise render with
        /// the GPU sink when available and store the result so the 2D map and later 3D visits
        /// benefit. A pixels-only cache entry is re-rendered, because the labels are wanted too.</summary>
        private static int[] GetTile(MapStyle style, RTTileStore store, RTImageDecoder decoder, int x, int y,
            double scale, int ts, out List<LabelCandidate> labels, out bool fromCache)
        {
            return GetTile(DrapeZoom, style, store, decoder, x, y, scale, ts, out labels, out fromCache);
        }

        internal static int[] GetTile(int zoom, MapStyle style, RTTileStore store, RTImageDecoder decoder, int x, int y,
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
            if (hasData) DiskTileCache.Save(zoom, x, y, scale, pixels, labels, store.Style.Suffix);
            Terrain3DLog.Write("drape tile z" + zoom + "/" + x + "/" + y + ": render " + renderMs + " ms = source data " + timing.StoreMs +
                               " ms (" + timing.StoreCalls + " fetches, " + timing.StoreKb + " KB) + other " + (renderMs - timing.StoreMs) +
                               " ms; save " + (total.ElapsedMilliseconds - renderMs) + " ms" +
                               (sink != null ? "; gpu " + sink.Metrics : "; CPU rasteriser"));
            return pixels;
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

        /// <summary>Own app-lifetime Direct2D tile device (never disposed - the 2D map's host has
        /// the same policy, see RendererModule), created once, sized for the largest render scale.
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
                    Terrain3DLog.Write("drape: tile GPU host created (" + _gpu.FeatureLevelName + ")");
                }
                catch (Exception ex)
                {
                    Terrain3DLog.Write("drape: tile GPU host FAILED, using the CPU rasteriser: " + ex.GetType().Name);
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

        // ---- place names -------------------------------------------------------------------

        private static List<PlaceLabel> BuildPlaceLabels(HeightField field, List<Candidate> candidates, int ts, double scale)
        {
            // Bigger map text = more important place (towns above hamlets above huts). Ties: shorter
            // names first, they are the least likely to be clutter.
            candidates.Sort((p, q) =>
            {
                int c = q.Label.Size.CompareTo(p.Label.Size);
                return c != 0 ? c : p.Label.Text.Length.CompareTo(q.Label.Text.Length);
            });

            var result = new List<PlaceLabel>();
            foreach (var cand in candidates)
            {
                if (result.Count >= MaxPlaceLabels) break;
                LabelCandidate l = cand.Label;
                string text = l.Text;
                if (string.IsNullOrWhiteSpace(text) || text.Length > 30) continue;
                if (char.IsDigit(text[0])) continue;                       // house numbers

                // Each tile also reports labels from its margin, which belong to the neighbour:
                // keep only anchors inside the tile itself so a name is not made twice.
                if (l.X < 0 || l.Y < 0 || l.X >= ts || l.Y >= ts) continue;

                double tx13 = (cand.TileX + l.X / ts) / 2.0;
                double ty13 = (cand.TileY + l.Y / ts) / 2.0;
                double x, z;
                field.TileFractionToLocal(tx13, ty13, out x, out z);
                if (!field.Contains(x, z)) continue;

                bool duplicate = false;
                foreach (var existing in result)
                {
                    double dx = existing.X - x, dz = existing.Z - z;
                    if (existing.Text == text && dx * dx + dz * dz < 600.0 * 600.0) { duplicate = true; break; }
                }
                if (duplicate) continue;

                float referenceSize = (float)(l.Size / scale);
                result.Add(new PlaceLabel
                {
                    Text = text,
                    X = (float)x,
                    Z = (float)z,
                    Y = field.HeightAt(x, z) + 8f,
                    SizePx = Math.Max(16f, Math.Min(28f, referenceSize * 1.5f)),
                });
            }
            return result;
        }
    }
}
